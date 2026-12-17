using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DuplaChance.Orquestrador;

/// <summary>
/// Estado do bilhete depois da chamada. Liquidou = false quando o bilhete ja nao estava Aberto
/// (nada foi feito). PremioCreditado e o retorno creditado: premio do Ganho, stake do Devolvido, 0 do Perdido.
/// </summary>
public sealed record LiquidacaoResultado(
    Guid BilheteId,
    bool Liquidou,
    StatusBilhete Status,
    decimal PremioCreditado,
    DateTimeOffset? LiquidadoEm);

/// <summary>Resumo de um fim de jogo: quantas selecoes foram apuradas e os bilhetes que fecharam.</summary>
public sealed record LiquidacaoJogoResultado(
    FixtureId Jogo, int SelecoesApuradas, IReadOnlyList<LiquidacaoResultado> BilhetesLiquidados);

/// <summary>Tipo do credito do retorno no livro-caixa (ver LiquidacaoService.TipoCredito).</summary>
public enum CreditoLiquidacao
{
    Nenhum,
    Premio,     // LedgerType.Premio, "Premio"
    Parcial,    // LedgerType.Liquidacao, "Liquidacao"
    Devolucao,  // LedgerType.ApostaDevolvida, "Aposta devolvida"
}

/// <summary>
/// Serializa as liquidacoes (singleton). Uma de cada vez, nao so por jogo: uma multipla tem pernas em
/// jogos diferentes, e dois fins de jogo simultaneos sobre o mesmo bilhete poderiam ler as pernas antes
/// um do outro e nenhum fechar o bilhete. Mesmo padrao do FatorOddsService (SemaphoreSlim(1, 1)).
/// </summary>
public sealed class TravaLiquidacao
{
    internal SemaphoreSlim Semaforo { get; } = new(1, 1);
}

/// <summary>
/// Liquida bilhetes: manual (gerente informa o resultado de cada selecao) ou automatica (fim de jogo
/// com o placar final, LiquidarJogo). O instante atual vem de fora.
///
/// Dinheiro: credita o retorno ANTES de marcar o bilhete, com a chave "premio:{bilhete}". Se o processo
/// cair no meio, o bilhete segue Aberto e a proxima tentativa repete a mesma chave: a Carteira nao
/// lanca de novo. Bilhete ja liquidado e pulado. Assim reprocessar o mesmo fim de jogo e no-op.
/// </summary>
public sealed class LiquidacaoService
{
    private readonly OrquestradorDbContext _db;
    private readonly IWalletService _carteira;
    private readonly IRegistroAuditoria? _auditoria;
    private readonly ILogger _log;
    private readonly TravaLiquidacao _trava;
    private readonly BarramentoBilhetes? _barramento;
    private readonly AvaliadorMercado _avaliador;
    private readonly ILiquidacaoExternaPort? _externa;
    private readonly IFechamentoPort? _fechamento;

    /// <param name="auditoria">Trilha de auditoria. Sem ela (testes de regra), nada e auditado.</param>
    /// <param name="barramento">Push "bilhete liquidado" para o navegador do cliente. Sem ele, nada e publicado.</param>
    public LiquidacaoService(
        OrquestradorDbContext db, IWalletService carteira,
        IRegistroAuditoria? auditoria = null, ILogger<LiquidacaoService>? log = null,
        TravaLiquidacao? trava = null, BarramentoBilhetes? barramento = null, AvaliadorMercado? avaliador = null,
        ILiquidacaoExternaPort? externa = null, IFechamentoPort? fechamento = null)
    {
        _fechamento = fechamento;
        _db = db;
        _carteira = carteira;
        _auditoria = auditoria;
        _log = log ?? NullLogger<LiquidacaoService>.Instance;
        _trava = trava ?? new TravaLiquidacao();
        _barramento = barramento;
        _avaliador = avaliador ?? AvaliadorMercado.Padrao;
        _externa = externa;
    }

    /// <summary>
    /// Liquidacao manual (gerente): resolve o que o automatico nao resolveu (mercado aguardando liquidacao
    /// manual) ou corrige antes do fim de jogo. Resultado por selecao: Won, Lost, Void, HalfWon ou HalfLost.
    /// Perna ja apurada pelo placar final fica como esta (o resultado do pedido para ela e ignorado). O
    /// retorno sai do CalculoRetorno, como no automatico. Bilhete que nao esta Aberto: no-op, devolve o
    /// estado atual. Com ator (acao de Gerente/Admin), a liquidacao feita agora vai para a auditoria; o no-op nao.
    /// </summary>
    /// <param name="agora">Instante da liquidacao (pode ser retroativo): carimba bilhete e premio.</param>
    /// <param name="auditadoEm">Quando a acao foi feita, para a auditoria. Padrao: o proprio "agora".</param>
    public LiquidacaoResultado LiquidarBilhete(
        Guid bilheteId, IReadOnlyDictionary<SelectionId, SettlementResult> resultadoPorSelecao, DateTimeOffset agora,
        Ator? ator = null, DateTimeOffset? auditadoEm = null)
    {
        _trava.Semaforo.Wait();
        try
        {
            var bilhete = _db.Bilhetes.Include(b => b.Selecoes).FirstOrDefault(b => b.Id == bilheteId)
                ?? throw new KeyNotFoundException($"Bilhete {bilheteId} nao encontrado.");

            if (bilhete.Status != StatusBilhete.Aberto)
                return Estado(bilhete, liquidou: false);

            var resultados = new Dictionary<BilheteSelecao, ResultadoSelecao>();
            foreach (var selecao in bilhete.Selecoes)
            {
                if (!resultadoPorSelecao.TryGetValue(new SelectionId(selecao.SelectionId), out var resultado))
                    throw new ArgumentException(
                        $"Falta o resultado da selecao {selecao.SelectionId}.", nameof(resultadoPorSelecao));
                resultados[selecao] = ResultadoSelecao.De(resultado) ?? throw new NotSupportedException(
                    $"Resultado {resultado} nao e suportado na liquidacao (use Won, Lost, Void, HalfWon ou HalfLost).");
            }
            foreach (var (selecao, resultado) in resultados)
                selecao.Apurar(resultado, placar: null); // ja apurada: no-op

            agora = agora.ToUniversalTime();
            var (status, valorPago) = Retorno(bilhete);
            Fechar(bilhete, status, valorPago, agora);
            var liquidado = Estado(bilhete, liquidou: true);

            if (ator is not null)
                Auditar(bilhete, ator, auditadoEm ?? agora, new Dictionary<string, string?>
                {
                    ["selecoes"] = string.Join(", ", bilhete.Selecoes.Select(s => $"{s.SelectionId}={s.Resultado}")),
                });
            Publicar(bilhete);
            return liquidado;
        }
        finally
        {
            _trava.Semaforo.Release();
        }
    }

    /// <summary>
    /// Grava o resultado final do jogo (resultado_jogo), se ainda nao houver: e dele que a reconciliacao
    /// liquida se o evento em memoria se perder. O primeiro resultado vale. Devolve o resultado gravado.
    /// </summary>
    public ResultadoJogo RegistrarResultado(JogoEncerrado fim, DateTimeOffset agora)
    {
        _trava.Semaforo.Wait();
        try
        {
            return RegistrarResultadoSemTrava(fim, agora.ToUniversalTime());
        }
        finally
        {
            _trava.Semaforo.Release();
        }
    }

    private ResultadoJogo RegistrarResultadoSemTrava(JogoEncerrado fim, DateTimeOffset agora)
    {
        if (_db.ResultadosJogo.Find(fim.JogoId.Value) is { } gravado)
        {
            if (gravado.PlacarCasa != fim.PlacarCasa || gravado.PlacarFora != fim.PlacarFora || gravado.Status != fim.Status)
                _log.LogWarning(
                    "Fim de jogo {Jogo} chegou de novo com outro resultado ({Novo} {NovoStatus}); vale o primeiro ({Placar} {Status})",
                    fim.JogoId.Value, $"{fim.PlacarCasa}-{fim.PlacarFora}", fim.Status,
                    $"{gravado.PlacarCasa}-{gravado.PlacarFora}", gravado.Status);
            return gravado;
        }
        var novo = new ResultadoJogo(fim.JogoId.Value, fim.PlacarCasa, fim.PlacarFora, fim.Status,
            fim.MercadosAnulados?.Select(m => m.Value), (fim.EncerradoEm ?? agora).ToUniversalTime(), agora,
            fim.SetsCasa, fim.SetsFora, fim.VencedorDesistencia, fim.IntervaloCasa, fim.IntervaloFora);
        _db.ResultadosJogo.Add(novo);
        try
        {
            _db.SaveChanges();
            return novo;
        }
        catch (DbUpdateException)
        {
            // Corrida com outro processo: vale o que ja foi gravado.
            _db.Entry(novo).State = EntityState.Detached;
            return _db.ResultadosJogo.AsNoTracking().First(r => r.JogoId == fim.JogoId.Value);
        }
    }

    /// <summary>
    /// Reconciliacao: liquida todo jogo com resultado gravado que ainda tem selecao a apurar (exceto as que
    /// esperam o gerente). Cobre o evento perdido; com o evento processado, nao acha nada (no-op).
    /// </summary>
    public IReadOnlyList<LiquidacaoJogoResultado> Reconciliar(DateTimeOffset agora)
    {
        var pendentes = _db.ResultadosJogo.AsNoTracking()
            .Where(r => _db.Set<BilheteSelecao>().Any(s => s.FixtureId == r.JogoId && s.Resultado == null && !s.AguardandoManual))
            .ToList();
        var feitos = new List<LiquidacaoJogoResultado>();
        foreach (var r in pendentes)
        {
            _log.LogWarning("Reconciliacao: jogo {Jogo} encerrado com selecao ainda pendente; liquidando", r.JogoId);
            feitos.Add(LiquidarJogo(new JogoEncerrado(new FixtureId(r.JogoId), r.PlacarCasa, r.PlacarFora, r.Status,
                r.ListaMercadosAnulados.Select(m => new MarketId(m)).ToList(), r.EncerradoEm, r.SetsCasa, r.SetsFora,
                r.VencedorDesistencia), agora));
        }
        return feitos;
    }

    /// <summary>
    /// Liquidacao automatica de um fim de jogo. Grava o resultado (o primeiro vale: um segundo evento com
    /// outro placar usa o gravado) e apura pelo placar toda selecao ainda nao apurada do jogo:
    /// Cancelado/Abandonado ou mercado anulado = devolvida; Desistencia (tenis) = Vencedor para quem avanca
    /// (com 1+ set completo) e games devolvidos; linha de quarto = duas metades; mercado que o
    /// avaliador nao conhece = AGUARDANDO MANUAL (sem resultado, auditoria + alerta, o bilhete segue Aberto).
    /// Fecha cada bilhete Aberto que ficou decidido (perna perdida, ou todas as pernas apuradas). Multipla
    /// com perna em jogo que nao terminou segue Aberta. Idempotente: selecao ja apurada e bilhete ja
    /// liquidado sao pulados, e o retorno usa a chave premio:{bilhete}. Audita cada liquidacao (Sistema).
    /// </summary>
    public LiquidacaoJogoResultado LiquidarJogo(JogoEncerrado fim, DateTimeOffset agora)
    {
        _trava.Semaforo.Wait();
        try
        {
            agora = agora.ToUniversalTime();
            var gravado = RegistrarResultadoSemTrava(fim, agora);
            fim = new JogoEncerrado(fim.JogoId, gravado.PlacarCasa, gravado.PlacarFora, gravado.Status,
                gravado.ListaMercadosAnulados.Select(m => new MarketId(m)).ToList(), gravado.EncerradoEm,
                gravado.SetsCasa, gravado.SetsFora, gravado.VencedorDesistencia, gravado.IntervaloCasa, gravado.IntervaloFora);
            var jogo = fim.JogoId.Value;
            var placar = new PlacarFinal(fim.PlacarCasa, fim.PlacarFora, fim.SetsCasa, fim.SetsFora, fim.IntervaloCasa, fim.IntervaloFora);
            var anulados = (fim.MercadosAnulados ?? []).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
            var jogoAnulado = fim.Status is StatusEncerramento.Cancelado or StatusEncerramento.Abandonado;

            var bilhetes = _db.Bilhetes.Include(b => b.Selecoes)
                .Where(b => b.Selecoes.Any(s => s.FixtureId == jogo && s.Resultado == null && !s.AguardandoManual))
                .OrderBy(b => b.CriadoEm)
                .ToList();

            // CLV: fechamento persistido (fechamento_clv) primeiro; o PriceBook em memoria so como fallback.
            var fechamentos = bilhetes.Count == 0 ? new Dictionary<string, decimal>()
                : _db.FechamentosClv.Where(f => f.FixtureId == jogo).ToDictionary(f => f.SelectionId, f => f.ProbJusta);

            var apuradas = 0;
            var liquidados = new List<LiquidacaoResultado>();
            foreach (var bilhete in bilhetes)
            {
                foreach (var s in bilhete.Selecoes.Where(s => s.FixtureId == jogo && s.Resultado is null && !s.AguardandoManual))
                {
                    // CLV: prob. justa de fechamento (ultimo preco pre-jogo) gravada na liquidacao.
                    if (s.PernaSameGame is null)
                        s.RegistrarFechamento(fechamentos.TryGetValue(s.SelectionId, out var fp)
                            ? fp : _fechamento?.ProbabilidadeJustaDeFechamento(new SelectionId(s.SelectionId)));
                    if (AvaliarSelecao(s, fim, placar, jogoAnulado, anulados) is { } resultado)
                    {
                        if (s.Apurar(resultado, placar))
                            apuradas++;
                    }
                    else if (s.MarcarAguardandoManual(placar))
                    {
                        // Cauda longa com liquidacao externa (escanteios/cartoes/props): segue retida, mas quem
                        // resolve e o LiquidacaoExterna (grade), nao o gerente. Sem porta: alerta o gerente.
                        if (AtendidaPorFora(s))
                            _log.LogInformation("Selecao {Selecao} do bilhete {Bilhete} aguardando liquidacao externa",
                                s.SelectionId, bilhete.Id);
                        else
                            AlertarManual(bilhete, s, placar, agora);
                    }
                }

                // Bilhete ja liquidado (ex.: multipla que perdeu em outro jogo): so grava o resultado da perna.
                var (status, valorPago) = bilhete.Status == StatusBilhete.Aberto
                    ? Retorno(bilhete)
                    : (StatusBilhete.Aberto, 0m);

                if (status == StatusBilhete.Aberto)
                {
                    _db.SaveChanges();
                    continue;
                }

                Fechar(bilhete, status, valorPago, agora);
                liquidados.Add(Estado(bilhete, liquidou: true));
                Auditar(bilhete, Ator.Sistema, agora, new Dictionary<string, string?>
                {
                    ["jogo"] = jogo,
                    ["placar"] = $"{placar.Casa}-{placar.Fora}",
                    ["sets"] = placar.SetsCasa is { } sc && placar.SetsFora is { } sf ? $"{sc}-{sf}" : null, // tenis
                    ["statusJogo"] = fim.Status.ToString(),
                    ["avancaPorDesistencia"] = fim.VencedorDesistencia, // tenis, so na desistencia
                    ["selecoes"] = string.Join(", ", bilhete.Selecoes.Select(s => $"{s.SelectionId}={s.Resultado?.ToString() ?? "Pendente"}")),
                });
                Publicar(bilhete);
            }

            _log.LogInformation(
                "Fim de jogo {Jogo} {Placar} ({Status}): {Apuradas} selecoes apuradas, {Liquidados} bilhetes liquidados",
                jogo, fim.SetsCasa is { } setsC && fim.SetsFora is { } setsF
                    ? $"{fim.PlacarCasa}-{fim.PlacarFora} games, sets {setsC}-{setsF}" // tenis
                        + (fim.VencedorDesistencia is { } avanca ? $", avanca {avanca}" : "")
                    : $"{fim.PlacarCasa}-{fim.PlacarFora}",
                fim.Status, apuradas, liquidados.Count);
            return new LiquidacaoJogoResultado(fim.JogoId, apuradas, liquidados);
        }
        finally
        {
            _trava.Semaforo.Release();
        }
    }

    /// <summary>A selecao e de mercado liquidado por fora (ILiquidacaoExternaPort)?</summary>
    public bool AtendidaPorFora(BilheteSelecao s)
        => _externa is not null
           && _externa.Atende(s.FixtureId, AvaliadorMercado.TipoEOpcao(s.FixtureId, s.MarketId, s.SelectionId).Tipo);

    /// <summary>
    /// Aplica vereditos EXTERNOS (POST /settlements/grade) a selecoes retidas (AguardandoManual). Cada veredito
    /// apura a sua selecao (uma vez so: ja apurada e pulada); cada bilhete Aberto que ficou decidido fecha
    /// pelo mesmo caminho do automatico: CalculoRetorno -> credito com a chave premio:{bilhete} -> auditoria
    /// (Sistema, com a fonte) -> push. Idempotente: repetir o mesmo lote nao credita de novo.
    /// </summary>
    /// <param name="vereditos">Id da selecao (BilheteSelecao.Id) -> resultado (Won, Lost, Void, HalfWon, HalfLost).</param>
    public IReadOnlyList<LiquidacaoResultado> AplicarResultadosExternos(
        IReadOnlyDictionary<long, SettlementResult> vereditos, string fonte, DateTimeOffset agora)
    {
        _trava.Semaforo.Wait();
        try
        {
            agora = agora.ToUniversalTime();
            // Estado fresco do banco DEPOIS da trava: o job leu as selecoes antes, e o motor interno (ou o gerente)
            // pode ter apurado outra perna/fechado o bilhete nesse meio tempo. Nada de decidir com entidade velha.
            _db.ChangeTracker.Clear();
            var ids = vereditos.Keys.ToList();
            var bilhetes = _db.Bilhetes.Include(b => b.Selecoes)
                .Where(b => b.Selecoes.Any(s => ids.Contains(s.Id)))
                .OrderBy(b => b.CriadoEm)
                .ToList();
            var liquidados = new List<LiquidacaoResultado>();
            foreach (var bilhete in bilhetes)
            {
                var aplicadas = new List<string>();
                foreach (var s in bilhete.Selecoes.Where(s => vereditos.ContainsKey(s.Id) && s.Resultado is null))
                {
                    if (ResultadoSelecao.De(vereditos[s.Id]) is not { } r) continue; // Pending: nada a fazer
                    if (s.Apurar(r, placar: null))
                        aplicadas.Add($"{s.SelectionId}={r.Resultado}");
                }
                if (aplicadas.Count == 0) continue;

                var (status, valorPago) = bilhete.Status == StatusBilhete.Aberto
                    ? Retorno(bilhete)
                    : (StatusBilhete.Aberto, 0m);
                if (status == StatusBilhete.Aberto)
                {
                    _db.SaveChanges();
                    continue;
                }

                Fechar(bilhete, status, valorPago, agora);
                liquidados.Add(Estado(bilhete, liquidou: true));
                Auditar(bilhete, Ator.Sistema, agora, new Dictionary<string, string?>
                {
                    ["fonte"] = fonte,
                    ["apuradasPorFora"] = string.Join(", ", aplicadas),
                    ["selecoes"] = string.Join(", ", bilhete.Selecoes.Select(s => $"{s.SelectionId}={s.Resultado?.ToString() ?? "Pendente"}")),
                });
                Publicar(bilhete);
            }
            _log.LogInformation("Liquidacao externa ({Fonte}): {Vereditos} vereditos, {Liquidados} bilhetes liquidados",
                fonte, vereditos.Count, liquidados.Count);
            return liquidados;
        }
        finally
        {
            _trava.Semaforo.Release();
        }
    }

    /// <summary>
    /// O provedor externo desistiu da selecao (ingradavel e final): passa para o gerente, com o motivo, pelo
    /// mesmo alerta da liquidacao manual (log + auditoria LiquidacaoPendenteManual), UMA vez (marca persistida na
    /// selecao). A selecao segue retida para o gerente.
    /// </summary>
    public void EncaminharAoGerente(long selecaoId, string motivo, DateTimeOffset agora)
    {
        _trava.Semaforo.Wait();
        try
        {
            _db.ChangeTracker.Clear();
            var s = _db.Set<BilheteSelecao>().FirstOrDefault(x => x.Id == selecaoId);
            if (s is null || !s.MarcarEncaminhadaAoGerente(agora.ToUniversalTime())) return; // ja entregue: sem 2o alerta
            _db.SaveChanges();
            var bilhete = _db.Bilhetes.First(b => b.Id == s.BilheteId);
            // Bilhete ja fechado (ex.: multipla que perdeu noutra perna): nada a decidir, sem alerta.
            if (bilhete.Status == StatusBilhete.Aberto)
                AlertarManual(bilhete, s, new PlacarFinal(s.PlacarCasa ?? 0, s.PlacarFora ?? 0), agora.ToUniversalTime(), motivo);
        }
        finally
        {
            _trava.Semaforo.Release();
        }
    }

    /// <summary>Resultado da selecao, ou null quando o mercado nao e liquidavel automaticamente.</summary>
    private ResultadoSelecao? AvaliarSelecao(
        BilheteSelecao s, JogoEncerrado fim, PlacarFinal placar, bool jogoAnulado, HashSet<string> anulados)
    {
        if (jogoAnulado || anulados.Contains(s.MarketId))
            return ResultadoSelecao.Devolvida;

        var (tipo, opcao) = AvaliadorMercado.TipoEOpcao(s.FixtureId, s.MarketId, s.SelectionId);
        // Desistencia (tenis): Vencedor para quem avanca (com 1+ set completo), o resto devolvido. Em outro
        // esporte nao ha vencedor_partida: tudo devolvido, como no Abandonado.
        if (fim.Status == StatusEncerramento.Desistencia)
            return AvaliadorTenis.AvaliarDesistencia(tipo, opcao, fim.SetsCasa, fim.SetsFora, fim.VencedorDesistencia);

        var (resultado, foraDeEscopo) = _avaliador.Avaliar(tipo, opcao, placar);
        return foraDeEscopo ? null : resultado;
    }

    /// <summary>Mercado nao liquidavel: alerta no log e na auditoria (uma vez por selecao) para o gerente.</summary>
    private void AlertarManual(Bilhete bilhete, BilheteSelecao s, PlacarFinal placar, DateTimeOffset agora, string? motivo = null)
    {
        var (tipo, opcao) = AvaliadorMercado.TipoEOpcao(s.FixtureId, s.MarketId, s.SelectionId);
        _log.LogWarning(
            "LIQUIDACAO MANUAL NECESSARIA: bilhete {Bilhete}, selecao {Selecao} (mercado {Tipo}, opcao {Opcao}) nao e liquidavel automaticamente; placar {Placar}. Resolver em POST /api/bilhetes/{Bilhete}/liquidar",
            bilhete.Id, s.SelectionId, tipo, opcao, $"{placar.Casa}-{placar.Fora}", bilhete.Id);
        _auditoria?.RegistrarAposAcao(new EventoAuditoria(
            AcaoAuditoria.LiquidacaoPendenteManual, Ator.Sistema, bilhete.ClientId, bilhete.Id,
            new Dictionary<string, string?>
            {
                ["jogo"] = s.FixtureId,
                ["placar"] = $"{placar.Casa}-{placar.Fora}",
                ["selecao"] = s.SelectionId,
                ["mercado"] = tipo,
                ["motivo"] = motivo ?? "mercado não liquidável automaticamente: aguardando liquidação manual",
            }, agora), _log);
    }

    /// <summary>
    /// Retorno pelo tipo do bilhete: simples/multipla pelo produto das pernas (CalculoRetorno); Criar Aposta como
    /// UNIDADE (CalculoCriarAposta: odd do combo, ou re-precificada pelo modelo se alguma perna anulou).
    /// </summary>
    public static (StatusBilhete Status, decimal ValorPago) Retorno(Bilhete bilhete)
    {
        if (bilhete.Tipo == BetType.CriarAposta)
        {
            var (st, valor, _) = CalculoCriarAposta.Calcular(bilhete);
            return (st, valor);
        }
        // Bilhete de pernas com bloco same-game: cada bloco resolve como unidade; depois o produto das pernas.
        if (CalculoPernas.TemBlocoSameGame(bilhete))
            return CalculoPernas.Calcular(bilhete);
        return CalculoRetorno.Calcular(bilhete.Valor, bilhete.Selecoes.Select(s => (s.Odd, s.ResultadoApurado)).ToList());
    }

    /// <summary>Credita o retorno (se houver) e so depois marca e grava o bilhete.</summary>
    private void Fechar(Bilhete bilhete, StatusBilhete status, decimal valorPago, DateTimeOffset agora)
    {
        // O mesmo "agora" carimba o lancamento (CriadoEm) e o bilhete (LiquidadoEm): os dois caem na
        // mesma semana do fechamento, mesmo numa liquidacao retroativa.
        // Tipo do credito no extrato (TipoCredito). A chave e a mesma em todos: um bilhete tem um retorno
        // so, por qualquer caminho.
        var cliente = new ClientId(bilhete.ClientId);
        var chave = $"premio:{bilhete.Id}";
        switch (TipoCredito(valorPago, bilhete.Valor, bilhete.Selecoes.Select(s => s.Resultado)))
        {
            case CreditoLiquidacao.Premio:
                _carteira.CreditarPremio(cliente, new Money(valorPago), chave, agora);
                break;
            case CreditoLiquidacao.Parcial:
                _carteira.CreditarLiquidacao(cliente, new Money(valorPago), chave, agora);
                break;
            case CreditoLiquidacao.Devolucao:
                _carteira.CreditarDevolucao(cliente, new Money(valorPago), chave, agora);
                break;
        }
        bilhete.Liquidar(status, valorPago, agora);
        _db.SaveChanges();
    }

    /// <summary>
    /// Como o retorno entra no extrato, pelo RETORNO contra o STAKE:
    /// <list type="bullet">
    /// <item>retorno = 0 (perdido): nenhum credito, so o debito "Aposta" do aceite;</item>
    /// <item>retorno &gt; stake: Premio (vitoria cheia, meio ganho, multipla com perna anulada e o resto ganho);</item>
    /// <item>0 &lt; retorno &lt; stake: Parcial ("Liquidacao"), ex.: meia-derrota de linha de quarto;</item>
    /// <item>retorno = stake com TODAS as pernas anuladas: Devolucao ("Aposta devolvida"), o void puro.</item>
    /// </list>
    /// Retorno = stake NAO implica void: numa multipla, perna ganha a 2.00 x perna meio perdida (x0.5) volta
    /// exatamente o stake. Sem void puro, esse empate cai em Parcial, nunca em "Aposta devolvida".
    /// </summary>
    public static CreditoLiquidacao TipoCredito(decimal valorPago, decimal stake, IEnumerable<SettlementResult?> pernas)
    {
        if (valorPago <= 0m)
            return CreditoLiquidacao.Nenhum;
        if (valorPago > stake)
            return CreditoLiquidacao.Premio;
        if (valorPago == stake && pernas.All(r => r == SettlementResult.Void))
            return CreditoLiquidacao.Devolucao;
        return CreditoLiquidacao.Parcial;
    }

    private void Auditar(Bilhete bilhete, Ator ator, DateTimeOffset em, Dictionary<string, string?> detalhes)
    {
        if (_auditoria is null)
            return;
        if (bilhete.Tipo == BetType.CriarAposta)
        {
            detalhes["tipo"] = "CriarAposta";
            detalhes["oddCombinada"] = bilhete.OddTotal.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            if (bilhete.Valor > 0 && bilhete.ValorPago is { } pago && pago > 0)
                detalhes["oddLiquidada"] = Math.Round(pago / bilhete.Valor, 2).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        }
        detalhes["resultado"] = bilhete.Status.ToString();
        detalhes["premioCreditado"] = DetalheAuditoria.Dinheiro(bilhete.ValorPago ?? 0m);
        detalhes["liquidadoEm"] = bilhete.LiquidadoEm?.ToString("O");
        _auditoria.RegistrarAposAcao(new EventoAuditoria(
            AcaoAuditoria.BilheteLiquidado, ator, bilhete.ClientId, bilhete.Id, detalhes, em), _log);
    }

    private void Publicar(Bilhete bilhete)
    {
        if (_barramento is null)
            return;
        try
        {
            var saldo = _carteira.SaldoDisponivel(new ClientId(bilhete.ClientId)).Amount;
            _barramento.Publicar(new BilheteLiquidadoEvento(
                bilhete.ClientId, bilhete.Id, bilhete.Status.ToString(), bilhete.ValorPago ?? 0m, saldo));
        }
        catch (Exception ex)
        {
            // O push e conveniencia: a liquidacao ja esta gravada; o front recarrega ao reconectar.
            _log.LogWarning(ex, "Falha ao publicar a liquidacao do bilhete {Bilhete}", bilhete.Id);
        }
    }

    private static LiquidacaoResultado Estado(Bilhete b, bool liquidou) => new(
        b.Id, liquidou, b.Status, b.ValorPago ?? (b.Status == StatusBilhete.Ganho ? b.PremioPotencial : 0m), b.LiquidadoEm);
}
