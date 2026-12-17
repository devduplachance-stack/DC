using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DuplaChance.Orquestrador;

/// <summary>Regras de aceite (secao "Aceite").</summary>
public sealed class AceiteOpcoes
{
    public const string Secao = "Aceite";

    /// <summary>
    /// Atraso do aceite ao vivo: a aposta com selecao ao vivo espera este tempo e so entra se, depois
    /// dele, o mercado continua aberto e a odd continua a mesma (protege contra quem ve o lance antes
    /// da suspensao chegar). 0 = sem espera (as checagens valem igual).
    /// </summary>
    public int AtrasoAceiteAoVivoSegundos { get; set; } = 2;
}

/// <summary>Espera do aceite ao vivo (abstraida para os testes simularem o que muda durante ela).</summary>
public interface IEsperaAceiteAoVivo
{
    void Esperar(TimeSpan tempo);
}

public sealed class EsperaAceiteAoVivo : IEsperaAceiteAoVivo
{
    public void Esperar(TimeSpan tempo)
    {
        if (tempo > TimeSpan.Zero)
            Thread.Sleep(tempo);
    }
}

/// <summary>
/// Motor de aceitacao: conta -> catalogo da casa -> precos da casa -> risco -> credito -> reserva + bilhete.
/// Para no primeiro passo que recusar. Na duvida, recusa (sem preco aberto vigente, nao aceita).
/// Fala com os outros modulos so pelas portas do Shared.
/// </summary>
public sealed class BetAcceptanceService : IBetAcceptanceService
{
    /// <summary>Inicio fixo do motivo da regra "uma selecao por jogo" (o front e os testes se apoiam nele).</summary>
    public const string PrefixoMotivoMesmoJogo = "múltipla aceita uma seleção por jogo";

    /// <summary>
    /// "múltipla aceita uma seleção por jogo: Flamengo x Corinthians tem 2 seleções no bilhete. Remova uma ou aposte
    /// em simples (combinar seleções do mesmo jogo será o Criar Aposta)."
    /// </summary>
    public static string MotivoMesmoJogo(SelectionLink exemplo, int quantas)
    {
        var jogo = exemplo.Mandante is { Length: > 0 } m && exemplo.Visitante is { Length: > 0 } v ? $"{m} x {v}" : exemplo.FixtureId.Value;
        return $"{PrefixoMotivoMesmoJogo}: {jogo} tem {quantas} seleções no bilhete. Remova uma ou aposte em simples "
               + "(combinar seleções do mesmo jogo será o Criar Aposta).";
    }

    private readonly OrquestradorDbContext _db;
    private readonly IContaPort _contas;
    private readonly IOddsIngestionPort _odds;
    private readonly IRiskEvaluator _risco;
    private readonly IWalletService _carteira;
    private readonly TimeProvider _relogio;
    private readonly TimeSpan _atrasoAoVivo;
    private readonly IEsperaAceiteAoVivo _espera;
    private readonly ICriarApostaPort? _criarAposta;
    private readonly ITurbinadasPort? _turbinadas;
    private readonly IControleJogoPort? _controleJogo;

    /// <summary>Motivo quando o bilhete nao bate com a oferta (turbinada/sugerida): pernas diferentes, fora de UM bloco same-game.</summary>
    public const string MotivoTurbinadaNaoConfere = "odd turbinada não confere com o bilhete";

    public BetAcceptanceService(
        OrquestradorDbContext db, IContaPort contas, IOddsIngestionPort odds, IRiskEvaluator risco,
        IWalletService carteira, TimeProvider relogio,
        IOptions<AceiteOpcoes>? opcoes = null, IEsperaAceiteAoVivo? espera = null, ICriarApostaPort? criarAposta = null,
        ITurbinadasPort? turbinadas = null, IControleJogoPort? controleJogo = null)
    {
        _controleJogo = controleJogo;
        _turbinadas = turbinadas;
        _criarAposta = criarAposta;
        _atrasoAoVivo = TimeSpan.FromSeconds(Math.Max(0, (opcoes?.Value ?? new AceiteOpcoes()).AtrasoAceiteAoVivoSegundos));
        _espera = espera ?? new EsperaAceiteAoVivo();
        _db = db;
        _contas = contas;
        _odds = odds;
        _risco = risco;
        _carteira = carteira;
        _relogio = relogio;
    }

    // Travas listradas por bilhete (cliente + requestId): o mesmo envio repetido AO MESMO TEMPO (duplo clique, retry)
    // espera o primeiro terminar e recebe o bilhete dele, sem refazer risco/reserva. Envios diferentes quase nunca
    // dividem trava (1024 listras). Entre instancias, quem segura sao os indices unicos (bilhete e lancamento).
    private static readonly object[] TravasEnvio = Enumerable.Range(0, 1024).Select(_ => new object()).ToArray();

    public PlacementResult Apostar(BetSlipInput aposta)
    {
        if (string.IsNullOrWhiteSpace(aposta.RequestId))
            return Recusar("identificador da requisição ausente");

        var bilheteId = Bilhete.IdPara(aposta.Cliente.Value, aposta.RequestId);
        lock (TravasEnvio[(bilheteId.GetHashCode() & int.MaxValue) % TravasEnvio.Length])
            return ApostarNaTrava(aposta, bilheteId);
    }

    private PlacementResult ApostarNaTrava(BetSlipInput aposta, Guid bilheteId)
    {
        // Idempotencia: a mesma requisicao devolve o bilhete que ela ja gerou, sem reservar de novo.
        var existente = _db.Bilhetes.AsNoTracking().FirstOrDefault(b => b.Id == bilheteId);
        if (existente is not null)
            return Aceito(existente);

        var invalido = Validar(aposta);
        if (invalido is not null)
            return Recusar(invalido);

        // 1) Conta: so a Bloqueada nao aposta.
        if (!_contas.PodeApostar(aposta.Cliente))
            return Recusar("conta bloqueada");

        // 1b) Jogo responsavel (o que o PROPRIO cliente definiu): autoexclusao, limite por aposta e limite de perda.
        //     Antes de tudo o mais, em todo tipo de bilhete (simples, multipla, Criar Aposta, oferta da casa).
        if (ChecarJogoResponsavel(aposta) is { } motivoControle)
            return Recusar(motivoControle);

        // Oferta da casa (Odd Turbinada / aposta sugerida): combo same-game de UM jogo. O bilhete tem de ser EXATAMENTE
        // o bloco da oferta (todas as pernas dela, uma chave de bloco so); a odd honrada e a da oferta vigente.
        if (aposta.Turbinada is { } idOferta)
        {
            if (aposta.Tipo == BetType.CriarAposta)
                return Recusar(MotivoTurbinadaNaoConfere);
            // Oferta que nao existe mais (um preco mexeu): "odd mudou", e o bilhete se atualiza com as odds vigentes.
            if (_turbinadas?.Vigente(idOferta) is not { } oferta)
                return Recusar("odd mudou");
            var chaves = aposta.Selecoes.Select(s => s.BlocoSameGame).Distinct().ToList();
            if (chaves is not [{ } _] || aposta.Selecoes.Count != oferta.Pernas.Count
                || !aposta.Selecoes.Select(s => s.SelectionId).ToHashSet().SetEquals(oferta.Pernas.Select(p => p.Selecao)))
                return Recusar(MotivoTurbinadaNaoConfere);
            return ApostarComPernas(aposta, bilheteId, oferta);
        }

        if (aposta.Tipo == BetType.CriarAposta)
            return ApostarCriarAposta(aposta, bilheteId);

        // Bilhete de pernas com bloco same-game (Criar aposta dentro da simples/multipla).
        if (aposta.Selecoes.Any(s => s.BlocoSameGame is not null))
            return ApostarComPernas(aposta, bilheteId);

        // 2) Catalogo da casa: o mercado e o jogo de cada selecao vem do book, nunca do cliente.
        var vinculos = new List<SelectionLink>(aposta.Selecoes.Count);
        foreach (var s in aposta.Selecoes)
        {
            var vinculo = _odds.ObterVinculo(s.SelectionId);
            if (vinculo is null)
                return Recusar("seleção indisponível");
            vinculos.Add(vinculo);
        }

        // Selecoes do mesmo jogo sao correlacionadas: multiplicar as odds pagaria a mais.
        // (Aposta combinada do mesmo jogo, com odd propria, e o "Criar Aposta", que fica para depois.)
        // Regra da multipla PADRAO (entre jogos): UMA selecao por jogo. Mensagem diz qual jogo repetiu.
        if (aposta.Tipo == BetType.Multipla
            && vinculos.GroupBy(v => v.FixtureId).FirstOrDefault(g => g.Count() > 1) is { } repetido)
            return Recusar(MotivoMesmoJogo(repetido.First(), repetido.Count()));

        // 3) Precos da casa: jogo ainda nao comecou, mercado aberto, selecao disponivel e odd igual a
        //    que o cliente viu. O inicio vem do catalogo da casa e o "agora" do relogio do app: esta e a
        //    defesa que vale, independente do que o front mostra ou de o feed ja ter atualizado o status.
        //    Selecao ao vivo (o book diz: mercado in-play de jogo Live) nao tem o corte do inicio; o
        //    bloqueio dela e a suspensao do mercado, checada aqui e de novo depois do atraso (3b).
        var agora = _relogio.GetUtcNow();
        var selecoes = new List<BilheteSelecao>(aposta.Selecoes.Count);
        var oddTotal = 1m;
        var oddsPorSelecao = new List<decimal>(aposta.Selecoes.Count);
        for (var i = 0; i < aposta.Selecoes.Count; i++)
        {
            var s = aposta.Selecoes[i];
            var vinculo = vinculos[i];

            if (!vinculo.AoVivo && vinculo.InicioJogo is { } inicio && inicio <= agora)
                return Recusar("jogo já começou");

            var preco = _odds.ObterPrecoAtual(s.SelectionId);
            if (ChecarPreco(vinculo, preco, s.OddVista) is { } motivo)
                return Recusar(motivo);
            var odd = preco!.Odd;

            // A odd e os ids que valem sao os da casa; os ids de jogo e mercado do cliente sao ignorados.
            oddTotal *= odd;
            oddsPorSelecao.Add(odd);
            var selecao = new BilheteSelecao(
                vinculo.FixtureId.Value, vinculo.MarketId.Value, vinculo.SelectionId.Value, odd, preco.Version);
            // O bilhete congela o que o cliente viu: se desenha sozinho depois, mesmo sem o jogo no book.
            selecao.RegistrarProbJustaAceite(preco!.ProbabilidadeJusta);
            selecao.Descrever(vinculo.Mandante, vinculo.Visitante, vinculo.Competicao, vinculo.NomeMercado, vinculo.RotuloSelecao,
                AvaliadorMercado.LinhaDoTipo(AvaliadorMercado.TipoEOpcao(
                    vinculo.FixtureId.Value, vinculo.MarketId.Value, vinculo.SelectionId.Value).Tipo));
            selecoes.Add(selecao);
        }

        // 3b) Ao vivo: espera o atraso de aceite e confere de novo as selecoes ao vivo. Suspendeu (gol,
        //     escanteio...) ou a odd mexeu nesse meio tempo -> recusa, como na primeira checagem.
        if (vinculos.Any(v => v.AoVivo))
        {
            _espera.Esperar(_atrasoAoVivo);
            for (var i = 0; i < aposta.Selecoes.Count; i++)
            {
                var vinculo = vinculos[i];
                if (!vinculo.AoVivo)
                    continue;
                var s = aposta.Selecoes[i];
                if (ChecarPreco(vinculo, _odds.ObterPrecoAtual(s.SelectionId), s.OddVista) is { } motivo)
                    return Recusar(motivo);
            }
        }

        // 4) Risco: Recusar para aqui; Descarregar aceita, mas marca o bilhete para a mesa de risco.
        var decisao = _risco.Avaliar(new BetContext(aposta, oddTotal, oddsPorSelecao));
        if (decisao.Resultado == RiskOutcome.Recusar)
            return Recusar(decisao.Motivo ?? "recusada pelo risco");
        var mesaDeRisco = decisao.Resultado == RiskOutcome.Descarregar;

        // 5) Credito.
        if (!_carteira.TemCredito(aposta.Cliente, aposta.Valor))
            return Recusar("crédito insuficiente");

        // 6) Reserva (idempotente pela chave) e grava o bilhete Aberto.
        _carteira.ReservarAposta(aposta.Cliente, aposta.Valor, $"aposta:{bilheteId}");

        var premioPotencial = Math.Round(aposta.Valor.Amount * oddTotal, 2, MidpointRounding.AwayFromZero);
        var bilhete = new Bilhete(
            bilheteId, aposta.Cliente.Value, aposta.RequestId, aposta.Tipo, aposta.Valor.Amount, oddTotal,
            premioPotencial, mesaDeRisco, mesaDeRisco ? decisao.Motivo : null,
            _relogio.GetUtcNow(), selecoes);

        return Gravar(bilhete);
    }

    /// <summary>Inicio fixo dos motivos de jogo responsavel (o front e os testes se apoiam neles).</summary>
    public const string PrefixoAutoexclusao = "autoexclusão ativa";
    public const string PrefixoLimitePorAposta = "valor acima do seu limite por aposta";
    public const string PrefixoLimitePerda = "a aposta ultrapassa seu limite de perda";

    private string? ChecarJogoResponsavel(BetSlipInput aposta)
    {
        var agora = _relogio.GetUtcNow();
        if (_controleJogo?.Obter(aposta.Cliente, agora) is not { } c)
            return null;
        if (c.AutoexcluidoAte is { } ate && ate > agora)
            return $"{PrefixoAutoexclusao} até {DataHoraBrasilia(ate)}: nenhuma aposta é aceita durante a autoexclusão.";
        var valor = aposta.Valor.Amount;
        if (c.LimitePorAposta is { } porAposta && valor > porAposta)
            return $"{PrefixoLimitePorAposta} ({Reais(porAposta)}). Diminua o valor ou ajuste o limite em Minha conta.";
        if (c.LimitePerda is { } limite)
        {
            var perda = Math.Max(0m, BilheteConsulta.PerdaLiquida(_db, aposta.Cliente.Value, agora.AddDays(-c.PeriodoPerdaDias)));
            if (perda + valor > limite)
                return $"{PrefixoLimitePerda} de {Reais(limite)} {Periodo(c.PeriodoPerdaDias)} "
                       + $"(disponível agora: {Reais(Math.Max(0m, limite - perda))}).";
        }
        return null;
    }

    // Brasil sem horario de verao desde 2019: UTC-3 fixo (sem depender do banco de fusos do SO).
    private static string DataHoraBrasilia(DateTimeOffset instante)
        => instante.ToOffset(TimeSpan.FromHours(-3)).ToString("dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " (horário de Brasília)";

    private static string Reais(decimal valor)
        => "R$ " + valor.ToString("#,##0.00", System.Globalization.CultureInfo.InvariantCulture).Replace(",", "#").Replace(".", ",").Replace("#", ".");

    private static string Periodo(int dias) => dias switch { 1 => "por dia", 7 => "por semana", 30 => "por mês", _ => $"a cada {dias} dias" };

    private PlacementResult Gravar(Bilhete bilhete)
    {
        _db.Bilhetes.Add(bilhete);
        try
        {
            _db.SaveChanges();
        }
        catch (DbUpdateException)
        {
            // Corrida: a mesma requisicao chegou duas vezes ao mesmo tempo e a outra gravou antes.
            _db.Entry(bilhete).State = EntityState.Detached;
            var gravado = _db.Bilhetes.AsNoTracking().FirstOrDefault(b => b.Id == bilhete.Id);
            if (gravado is null)
                throw; // a falha foi outra coisa
            return Aceito(gravado);
        }

        return Aceito(bilhete);
    }

    /// <summary>
    /// Criar Aposta (same-game, pre-jogo): a casa cota de novo (ICriarApostaPort valida escopo, jogo unico,
    /// mercados abertos e a compatibilidade das pernas) e confere a odd COMBINADA vista. A odd do bilhete e a do
    /// combo (probabilidade conjunta do modelo de gols), NUNCA o produto das pernas. O risco ve essa odd. O
    /// bilhete guarda os parametros do modelo para re-precificar se uma perna anular na liquidacao.
    /// </summary>
    private PlacementResult ApostarCriarAposta(BetSlipInput aposta, Guid bilheteId)
    {
        if (_criarAposta is null)
            return Recusar("Criar Aposta indisponível");
        var r = _criarAposta.Cotar(aposta.Selecoes.Select(s => s.SelectionId).ToList());
        if (r.Cotacao is not { } c)
            return Recusar(r.Motivo ?? "Criar Aposta recusado");
        if (c.Inicio <= _relogio.GetUtcNow())
            return Recusar("jogo já começou");
        if (aposta.OddCombinadaVista is not { } vista)
            return Recusar("informe a odd combinada do Criar Aposta");
        if (vista != c.Odd)
            return Recusar("odd mudou");

        var selecoes = c.Pernas.Select(p =>
        {
            var s = new BilheteSelecao(c.Jogo.Value, p.MarketId.Value, p.SelectionId.Value, p.OddReferencia, 0);
            s.Descrever(c.Mandante, c.Visitante, c.Competicao, p.NomeMercado, p.Rotulo, p.Linha);
            return s;
        }).ToList();

        var decisao = _risco.Avaliar(new BetContext(aposta, c.Odd));
        if (decisao.Resultado == RiskOutcome.Recusar)
            return Recusar(decisao.Motivo ?? "recusada pelo risco");
        var mesaDeRisco = decisao.Resultado == RiskOutcome.Descarregar;

        if (!_carteira.TemCredito(aposta.Cliente, aposta.Valor))
            return Recusar("crédito insuficiente");
        _carteira.ReservarAposta(aposta.Cliente, aposta.Valor, $"aposta:{bilheteId}");

        var bilhete = new Bilhete(
            bilheteId, aposta.Cliente.Value, aposta.RequestId, BetType.CriarAposta, aposta.Valor.Amount, c.Odd,
            Math.Round(aposta.Valor.Amount * c.Odd, 2, MidpointRounding.AwayFromZero), mesaDeRisco,
            mesaDeRisco ? decisao.Motivo : null, _relogio.GetUtcNow(), selecoes);
        bilhete.DefinirCriarAposta(c.Modelo, c.Margem, c.OddBase);
        return Gravar(bilhete);
    }

    /// <summary>Recusa de bilhete de pernas com duas pernas do mesmo jogo.</summary>
    public static string MotivoJogoEmDuasPernas(string jogo)
        => $"{PrefixoMotivoMesmoJogo}: {jogo} aparece em mais de uma perna. Junte as seleções desse jogo no Criar aposta ou remova uma.";

    /// <summary>
    /// Bilhete de PERNAS: uma aposta, um valor, odd total = PRODUTO das odds das pernas. Perna = selecao simples
    /// (preco da casa, odd vista conferida como sempre) ou BLOCO same-game (selecoes com a mesma chave de bloco:
    /// re-cotado pelo ICriarApostaPort, odd combinada vista conferida). Odd de qualquer perna diferente da vista
    /// = a odd total mudou = "odd mudou". Um jogo so pode estar em UMA perna (simples ou bloco). O tipo e
    /// automatico: 1 perna = Simples, 2+ = Multipla. Risco sobre a odd total.
    /// </summary>
    private PlacementResult ApostarComPernas(BetSlipInput aposta, Guid bilheteId, OfertaTurbinada? oferta = null)
    {
        var agora = _relogio.GetUtcNow();
        var selecoes = new List<BilheteSelecao>(aposta.Selecoes.Count);
        var jogos = new List<(string Jogo, string Descricao)>();
        var vinculosAoVivo = new List<(SelectionLink Vinculo, BetSelectionInput Selecao)>();
        var oddTotal = 1m;
        var oddsPorSelecao = new List<decimal>();
        var indiceBloco = 0;

        // Pernas na ordem do pedido: cada bloco (pela chave) na posicao da sua primeira selecao.
        var pernas = aposta.Selecoes
            .Select((s, i) => (s, i))
            .GroupBy(x => x.s.BlocoSameGame is { } k ? $"bloco:{k}" : $"simples:{x.i}")
            .Select(g => g.Select(x => x.s).ToList())
            .ToList();

        foreach (var perna in pernas)
        {
            if (oferta is not null) // o bloco da oferta: odd da oferta, precos conferidos pela versao
            {
                if (ApostarBlocoOferta(perna, oferta, agora, ++indiceBloco, selecoes) is { } recusa)
                    return Recusar(recusa);
                oddTotal *= oferta.OddTurbinada;
                jogos.Add((oferta.Pernas[0].Jogo.Value, oferta.Titulo));
                continue;
            }

            if (perna.Count >= 2) // bloco same-game (bloco de 1 selecao e uma perna simples)
            {
                if (_criarAposta is null)
                    return Recusar("Criar Aposta indisponível");
                var r = _criarAposta.Cotar(perna.Select(s => s.SelectionId).ToList());
                if (r.Cotacao is not { } c)
                    return Recusar(r.Motivo ?? "Criar Aposta recusado");
                if (c.Inicio <= agora)
                    return Recusar("jogo já começou");
                if (perna.Select(s => s.OddBlocoVista).FirstOrDefault(o => o is not null) is not { } vista)
                    return Recusar("informe a odd combinada do Criar aposta");
                if (vista != c.Odd)
                    return Recusar("odd mudou");

                indiceBloco++;
                foreach (var p in c.Pernas)
                {
                    var sel = new BilheteSelecao(c.Jogo.Value, p.MarketId.Value, p.SelectionId.Value, p.OddReferencia, 0);
                    sel.Descrever(c.Mandante, c.Visitante, c.Competicao, p.NomeMercado, p.Rotulo, p.Linha);
                    sel.DefinirPernaSameGame(indiceBloco, c.Modelo, c.Margem, c.Odd, c.OddBase);
                    selecoes.Add(sel);
                }
                oddTotal *= c.Odd;
                jogos.Add((c.Jogo.Value, c.Mandante is { } m && c.Visitante is { } v ? $"{m} x {v}" : c.Jogo.Value));
                continue;
            }

            var s0 = perna[0];
            if (_odds.ObterVinculo(s0.SelectionId) is not { } vinculo)
                return Recusar("seleção indisponível");
            if (!vinculo.AoVivo && vinculo.InicioJogo is { } inicio && inicio <= agora)
                return Recusar("jogo já começou");
            var preco = _odds.ObterPrecoAtual(s0.SelectionId);
            if (ChecarPreco(vinculo, preco, s0.OddVista) is { } motivo)
                return Recusar(motivo);

            var selecao = new BilheteSelecao(vinculo.FixtureId.Value, vinculo.MarketId.Value, vinculo.SelectionId.Value, preco!.Odd, preco.Version);
            selecao.RegistrarProbJustaAceite(preco!.ProbabilidadeJusta);
            selecao.Descrever(vinculo.Mandante, vinculo.Visitante, vinculo.Competicao, vinculo.NomeMercado, vinculo.RotuloSelecao,
                AvaliadorMercado.LinhaDoTipo(AvaliadorMercado.TipoEOpcao(
                    vinculo.FixtureId.Value, vinculo.MarketId.Value, vinculo.SelectionId.Value).Tipo));
            selecoes.Add(selecao);
            oddTotal *= preco.Odd;
            oddsPorSelecao.Add(preco.Odd);
            jogos.Add((vinculo.FixtureId.Value,
                vinculo.Mandante is { Length: > 0 } m2 && vinculo.Visitante is { Length: > 0 } v2 ? $"{m2} x {v2}" : vinculo.FixtureId.Value));
            if (vinculo.AoVivo)
                vinculosAoVivo.Add((vinculo, s0));
        }

        // Um jogo, uma perna: o que e do mesmo jogo vai junto no bloco same-game (correlacao precificada).
        if (jogos.GroupBy(j => j.Jogo).FirstOrDefault(g => g.Count() > 1) is { } repetido)
            return Recusar(MotivoJogoEmDuasPernas(repetido.First().Descricao));

        // Ao vivo (so pernas simples: o bloco e pre-jogo): atraso de aceite e nova conferencia.
        if (vinculosAoVivo.Count > 0)
        {
            _espera.Esperar(_atrasoAoVivo);
            foreach (var (vinculo, s) in vinculosAoVivo)
                if (ChecarPreco(vinculo, _odds.ObterPrecoAtual(s.SelectionId), s.OddVista) is { } motivo)
                    return Recusar(motivo);
        }

        var tipo = pernas.Count == 1 ? BetType.Simples : BetType.Multipla;
        var decisao = _risco.Avaliar(new BetContext(aposta with { Tipo = tipo }, oddTotal, oddsPorSelecao));
        if (decisao.Resultado == RiskOutcome.Recusar)
            return Recusar(decisao.Motivo ?? "recusada pelo risco");
        var mesaDeRisco = decisao.Resultado == RiskOutcome.Descarregar;

        if (!_carteira.TemCredito(aposta.Cliente, aposta.Valor))
            return Recusar("crédito insuficiente");
        _carteira.ReservarAposta(aposta.Cliente, aposta.Valor, $"aposta:{bilheteId}");

        var bilhete = new Bilhete(
            bilheteId, aposta.Cliente.Value, aposta.RequestId, tipo, aposta.Valor.Amount, oddTotal,
            Math.Round(aposta.Valor.Amount * oddTotal, 2, MidpointRounding.AwayFromZero), mesaDeRisco,
            mesaDeRisco ? decisao.Motivo : null, agora, selecoes);
        return Gravar(bilhete);
    }

    /// <summary>
    /// Bloco de uma oferta da casa (turbinada/sugerida): o jogo nao comecou; cada perna com mercado aberto, preco aberto e
    /// a MESMA versao da oferta (preco mexeu = a oferta e outra); a odd combinada vista e a da oferta. A casa NAO re-cota:
    /// vale a odd da oferta. O bloco guarda o modelo e a margem implicita para re-precificar se uma perna anular.
    /// </summary>
    private string? ApostarBlocoOferta(IReadOnlyList<BetSelectionInput> perna, OfertaTurbinada oferta, DateTimeOffset agora,
        int indiceBloco, List<BilheteSelecao> selecoes)
    {
        if (oferta.Modelo is not { } modelo || oferta.Margem is not { } margem)
            return MotivoTurbinadaNaoConfere;
        if (perna.Select(s => s.OddBlocoVista).FirstOrDefault(o => o is not null) is not { } vista || vista != oferta.OddTurbinada)
            return "odd mudou";
        foreach (var p in oferta.Pernas)
        {
            if (_odds.ObterVinculo(p.Selecao) is not { } vinculo)
                return "seleção indisponível";
            if (vinculo.AoVivo || (vinculo.InicioJogo is { } inicio && inicio <= agora))
                return "jogo já começou";
            var preco = _odds.ObterPrecoAtual(p.Selecao);
            if (ChecarPreco(vinculo, preco, p.OddOriginal) is { } motivo)
                return motivo;
            if (preco!.Version != p.Versao)
                return "odd mudou";
            var sel = new BilheteSelecao(vinculo.FixtureId.Value, vinculo.MarketId.Value, vinculo.SelectionId.Value, preco.Odd, preco.Version);
            sel.RegistrarProbJustaAceite(preco.ProbabilidadeJusta);
            sel.Descrever(vinculo.Mandante, vinculo.Visitante, vinculo.Competicao, vinculo.NomeMercado, vinculo.RotuloSelecao,
                AvaliadorMercado.LinhaDoTipo(AvaliadorMercado.TipoEOpcao(
                    vinculo.FixtureId.Value, vinculo.MarketId.Value, vinculo.SelectionId.Value).Tipo));
            sel.DefinirPernaSameGame(indiceBloco, modelo, margem, oferta.OddTurbinada, oferta.OddTurbinada);
            selecoes.Add(sel);
        }
        return null;
    }

    /// <summary>Mercado aberto, selecao com preco aberto e odd igual a vista; senao o motivo da recusa.</summary>
    private string? ChecarPreco(SelectionLink vinculo, Price? preco, decimal oddVista)
    {
        if (!_odds.MercadoAberto(vinculo.MarketId))
            return "mercado fechado";
        if (preco is null || preco.Estado != PriceState.Open || preco.Odd <= 1m)
            return "seleção indisponível";
        if (preco.Odd != oddVista)
            return "odd mudou";
        return null;
    }

    private static string? Validar(BetSlipInput aposta)
    {
        if (aposta.Valor.Amount <= 0m)
            return "valor da aposta deve ser positivo";

        // Bilhete de pernas (com bloco same-game): o tipo e automatico pelo numero de pernas.
        if (aposta.Selecoes.Any(s => s.BlocoSameGame is not null))
            return aposta.Tipo is BetType.Simples or BetType.Multipla ? null : "tipo de aposta não suportado";

        return aposta.Tipo switch
        {
            BetType.Simples when aposta.Selecoes.Count == 1 => null,
            BetType.Simples => "aposta simples deve ter exatamente uma seleção",
            BetType.Multipla when aposta.Selecoes.Count >= 2 => null,
            BetType.Multipla => "aposta múltipla deve ter pelo menos duas seleções",
            BetType.CriarAposta when aposta.Selecoes.Count >= 2 => null,
            BetType.CriarAposta => "Criar Aposta precisa de pelo menos duas seleções do mesmo jogo",
            _ => "tipo de aposta não suportado",
        };
    }

    private static PlacementResult Aceito(Bilhete b) => new(
        b.MesaDeRisco ? PlacementStatus.EnviadaParaDescarrego : PlacementStatus.Aceita,
        new BetId(b.Id), b.OddTotal, new Money(b.PremioPotencial), b.MotivoRisco);

    private static PlacementResult Recusar(string motivo)
        => new(PlacementStatus.Recusada, null, null, null, motivo);
}
