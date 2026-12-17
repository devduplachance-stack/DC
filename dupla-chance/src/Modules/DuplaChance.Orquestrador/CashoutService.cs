using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DuplaChance.Orquestrador;

/// <summary>Secao "Cashout".</summary>
public sealed class CashoutOpcoes
{
    public const string Secao = "Cashout";

    /// <summary>Liga/desliga a oferta de cashout (desligado: toda cotacao sai indisponivel).</summary>
    public bool Habilitado { get; set; } = true;

    /// <summary>Margem da casa sobre o valor justo (0,06 = oferta 6% abaixo do justo). Entre 0 e 0,5.</summary>
    public decimal Margem { get; set; } = 0.06m;
}

/// <summary>Cotacao de cashout: disponivel com valor e versao, ou o motivo de nao estar.</summary>
public sealed record CotacaoCashout(bool Disponivel, decimal? Valor, string? Versao, string? Motivo)
{
    public static CotacaoCashout Indisponivel(string motivo) => new(false, null, null, motivo);
}

/// <summary>Resultado do POST: executado (com o valor creditado) ou recusado (motivo + cotacao nova, se houver).</summary>
public sealed record ExecucaoCashout(bool Executado, decimal? ValorPago, string? Motivo, CotacaoCashout? NovaCotacao);

/// <summary>
/// Cashout: a casa recompra a aposta ABERTA antes da liquidacao, pelo valor das odds atuais menos a margem.
/// <para>
/// Valor = stake x Produto(perna) x (1 - Margem), arredondado para BAIXO no centavo (a casa nunca oferta acima do
/// justo). Cada perna entra com:
/// </para>
/// <list type="bullet">
/// <item>pendente simples: odd tomada x prob. justa atual (de-vigada) da selecao;</item>
/// <item>pendente bloco same-game (e o bilhete Criar aposta inteiro): odd tomada do bloco x prob. conjunta justa
/// do ModeloGols recalibrado AGORA (a cotacao do Criar aposta, ICriarApostaPort);</item>
/// <item>ja apurada: o multiplicador do resultado (ganha = odd tomada, prob 1; devolvida = 1; meio ganho/perdido);</item>
/// <item>perdida: cashout indisponivel (o bilhete vai red).</item>
/// </list>
/// Indisponivel tambem com mercado suspenso, sem preco (jogo encerrando) ou jogo terminado aguardando liquidacao.
/// A execucao roda na MESMA trava da liquidacao (TravaLiquidacao): ou o jogo liquida, ou o cashout encerra, nunca os
/// dois. Credito idempotente pela chave "cashout:{bilhete}".
/// </summary>
public sealed class CashoutService
{
    public const string MotivoValorMudou = "valor mudou";
    public const string MotivoEncerrada = "aposta já encerrada";

    private readonly OrquestradorDbContext _db;
    private readonly IOddsIngestionPort _odds;
    private readonly IWalletService _carteira;
    private readonly TimeProvider _relogio;
    private readonly TravaLiquidacao _trava;
    private readonly CashoutOpcoes _opcoes;
    private readonly ICriarApostaPort? _criarAposta;
    private readonly IRegistroAuditoria? _auditoria;
    private readonly BarramentoBilhetes? _barramento;
    private readonly IEsperaAceiteAoVivo _espera;
    private readonly TimeSpan _atrasoAoVivo;
    private readonly ILogger _log;

    public CashoutService(
        OrquestradorDbContext db, IOddsIngestionPort odds, IWalletService carteira, TimeProvider relogio, TravaLiquidacao trava,
        IOptions<CashoutOpcoes>? opcoes = null, ICriarApostaPort? criarAposta = null, IRegistroAuditoria? auditoria = null,
        BarramentoBilhetes? barramento = null, IEsperaAceiteAoVivo? espera = null, IOptions<AceiteOpcoes>? aceite = null,
        ILogger<CashoutService>? log = null)
    {
        _db = db;
        _odds = odds;
        _carteira = carteira;
        _relogio = relogio;
        _trava = trava;
        _opcoes = opcoes?.Value ?? new CashoutOpcoes();
        _criarAposta = criarAposta;
        _auditoria = auditoria;
        _barramento = barramento;
        _espera = espera ?? new EsperaAceiteAoVivo();
        _atrasoAoVivo = TimeSpan.FromSeconds(Math.Max(0, (aceite?.Value ?? new AceiteOpcoes()).AtrasoAceiteAoVivoSegundos));
        _log = log ?? NullLogger<CashoutService>.Instance;
    }

    /// <summary>Cotacao atual do bilhete do cliente; null se o bilhete nao existe ou nao e dele.</summary>
    public CotacaoCashout? Cotar(Guid bilheteId, Guid clienteId)
    {
        var bilhete = _db.Bilhetes.AsNoTracking().Include(b => b.Selecoes).FirstOrDefault(b => b.Id == bilheteId && b.ClientId == clienteId);
        return bilhete is null ? null : Cotar(bilhete).Cotacao;
    }

    /// <summary>
    /// Executa o cashout se o valor que o cliente viu ainda e o valor atual. Bilhete com perna ao vivo espera o atraso
    /// de aceite ao vivo antes de conferir (como a aposta). Null se o bilhete nao existe ou nao e dele.
    /// </summary>
    public ExecucaoCashout? Executar(Guid bilheteId, Guid clienteId, decimal valorVisto, string? versaoVista, Ator? ator = null)
    {
        var previa = _db.Bilhetes.AsNoTracking().Include(b => b.Selecoes).FirstOrDefault(b => b.Id == bilheteId && b.ClientId == clienteId);
        if (previa is null) return null;
        var (cotacaoPrevia, aoVivo) = Cotar(previa);
        if (!Confere(cotacaoPrevia, valorVisto))
            return Recusa(cotacaoPrevia);
        if (aoVivo)
            _espera.Esperar(_atrasoAoVivo);

        _trava.Semaforo.Wait();
        try
        {
            var bilhete = _db.Bilhetes.Include(b => b.Selecoes).First(b => b.Id == bilheteId);
            var (cotacao, _) = Cotar(bilhete);
            if (!Confere(cotacao, valorVisto))
                return Recusa(cotacao);

            var valor = cotacao.Valor!.Value;
            var agora = _relogio.GetUtcNow();
            // Mesma ordem da liquidacao: credita (idempotente pela chave) e depois marca o bilhete.
            _carteira.CreditarCashout(new ClientId(bilhete.ClientId), new Money(valor), $"cashout:{bilhete.Id}", agora);
            bilhete.EncerrarPorCashout(valor, agora);
            _db.SaveChanges();

            Auditar(bilhete, ator ?? new Ator(Guid.Empty, Perfis.Cliente), agora, versaoVista, cotacao.Versao);
            Publicar(bilhete);
            return new ExecucaoCashout(true, valor, null, null);
        }
        finally
        {
            _trava.Semaforo.Release();
        }
    }

    private static bool Confere(CotacaoCashout c, decimal valorVisto) => c.Disponivel && c.Valor == decimal.Round(valorVisto, 2);

    private static ExecucaoCashout Recusa(CotacaoCashout atual)
        => atual.Disponivel
            ? new ExecucaoCashout(false, null, MotivoValorMudou, atual)
            : new ExecucaoCashout(false, null, atual.Motivo, atual);

    /// <summary>A cotacao (regras da classe) e se alguma perna pendente esta ao vivo.</summary>
    public (CotacaoCashout Cotacao, bool AoVivo) Cotar(Bilhete b)
    {
        if (!_opcoes.Habilitado) return (CotacaoCashout.Indisponivel("cashout indisponível no momento"), false);
        if (b.Status != StatusBilhete.Aberto) return (CotacaoCashout.Indisponivel(MotivoEncerrada), false);

        var fator = 1m;
        var aoVivo = false;
        var assinatura = new StringBuilder();
        var pernas = b.Tipo == BetType.CriarAposta && b.Selecoes.All(s => s.PernaSameGame is null)
            ? [(Odd: b.OddTotal, Selecoes: b.Selecoes, Bloco: true)]
            : b.Selecoes.GroupBy(s => s.PernaSameGame is { } p ? $"sgm:{p}" : $"sel:{s.SelectionId}")
                .Select(g => g.ToList())
                .Select(l => (Odd: l[0].PernaSameGame is null ? l[0].Odd : l[0].OddPerna ?? 0m, Selecoes: l, Bloco: l[0].PernaSameGame is not null))
                .ToList();

        foreach (var (odd, selecoes, bloco) in pernas)
        {
            var perna = bloco ? Bloco(b, odd, selecoes, assinatura) : Simples(selecoes[0], assinatura);
            if (perna.Motivo is { } motivo) return (CotacaoCashout.Indisponivel(motivo), false);
            fator *= perna.Fator;
            aoVivo |= perna.AoVivo;
        }

        var margem = Math.Clamp(_opcoes.Margem, 0m, 0.5m);
        var valor = Math.Floor(b.Valor * fator * (1m - margem) * 100m) / 100m;
        if (valor <= 0m) return (CotacaoCashout.Indisponivel("valor de cashout abaixo do mínimo"), false);
        assinatura.Append(CultureInfo.InvariantCulture, $"v={valor}");
        return (new CotacaoCashout(true, valor, Versao(assinatura.ToString()), null), aoVivo);
    }

    private readonly record struct Perna(decimal Fator, bool AoVivo, string? Motivo)
    {
        public static Perna Falha(string motivo) => new(0m, false, motivo);
    }

    private Perna Simples(BilheteSelecao s, StringBuilder assinatura)
    {
        if (s.ResultadoApurado is { } r)
        {
            if (r.Resultado == SettlementResult.Lost) return Perna.Falha("uma seleção já perdeu");
            assinatura.Append(CultureInfo.InvariantCulture, $"{s.SelectionId}={r.Resultado};");
            return new Perna(r.Multiplicador(s.Odd), false, null);
        }
        if (s.AguardandoManual) return Perna.Falha("jogo encerrado, aguardando liquidação");

        var id = new SelectionId(s.SelectionId);
        if (_odds.ObterPrecoAtual(id) is not { } preco) return Perna.Falha("jogo encerrando: sem preço para o cashout");
        if (preco.Estado != PriceState.Open || !_odds.MercadoAberto(new MarketId(s.MarketId)))
            return Perna.Falha("mercado suspenso");
        if (_odds.ProbabilidadeJustaAtual(id) is not { } prob) return Perna.Falha("sem preço justo para o cashout");
        assinatura.Append(CultureInfo.InvariantCulture, $"{s.SelectionId}@{preco.Version}:{prob};");
        return new Perna(s.Odd * prob, _odds.ObterVinculo(id)?.AoVivo == true, null);
    }

    private Perna Bloco(Bilhete b, decimal odd, IReadOnlyList<BilheteSelecao> selecoes, StringBuilder assinatura)
    {
        if (odd <= 0m) return Perna.Falha("aposta sem odd do bloco");
        if (selecoes.Any(s => s.Resultado is SettlementResult.Lost or SettlementResult.HalfLost))
            return Perna.Falha("uma seleção já perdeu");
        if (selecoes.All(s => s.Resultado is not null and not SettlementResult.Pending))
        {
            // Bloco ja apurado inteiro (raro: o jogo terminou e o bilhete espera outra perna): o retorno do bloco.
            var (oddBloco, resultado) = b.Tipo == BetType.CriarAposta && selecoes.All(s => s.PernaSameGame is null)
                ? (CalculoCriarAposta.Calcular(b).OddLiquidada ?? 0m, ResultadoSelecao.Ganha)
                : CalculoPernas.Bloco(b.Id, selecoes);
            assinatura.Append(CultureInfo.InvariantCulture, $"bloco:{selecoes[0].SelectionId}={oddBloco};");
            return new Perna(resultado!.Multiplicador(oddBloco), false, null);
        }
        if (selecoes.Any(s => s.Resultado is not null || s.AguardandoManual))
            return Perna.Falha("jogo encerrado, aguardando liquidação");
        if (_criarAposta is null) return Perna.Falha("cashout de Criar aposta indisponível");

        var cotacao = _criarAposta.Cotar(selecoes.Select(s => new SelectionId(s.SelectionId)).ToList());
        if (cotacao.Cotacao is not { } c || c.Probabilidade is not (> 0m and < 1m))
            return Perna.Falha(cotacao.Motivo is { } m ? $"Criar aposta sem cotação agora ({m})" : "Criar aposta sem cotação agora");
        assinatura.Append(CultureInfo.InvariantCulture, $"bloco:{selecoes[0].SelectionId}:{c.Probabilidade};");
        return new Perna(odd * c.Probabilidade, false, null);
    }

    private static string Versao(string assinatura)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(assinatura)).AsSpan(0, 8)).ToLowerInvariant();

    private void Auditar(Bilhete bilhete, Ator ator, DateTimeOffset em, string? versaoVista, string? versaoAtual)
    {
        if (_auditoria is null) return;
        _auditoria.RegistrarAposAcao(new EventoAuditoria(AcaoAuditoria.Cashout, ator, bilhete.ClientId, bilhete.Id,
            new Dictionary<string, string?>
            {
                ["valor"] = DetalheAuditoria.Dinheiro(bilhete.ValorPago ?? 0m),
                ["stake"] = DetalheAuditoria.Dinheiro(bilhete.Valor),
                ["oddTotal"] = bilhete.OddTotal.ToString("0.00", CultureInfo.InvariantCulture),
                ["margem"] = _opcoes.Margem.ToString("0.####", CultureInfo.InvariantCulture),
                ["versaoVista"] = versaoVista,
                ["versao"] = versaoAtual,
            }, em), _log);
    }

    private void Publicar(Bilhete bilhete)
    {
        if (_barramento is null) return;
        try
        {
            var saldo = _carteira.SaldoDisponivel(new ClientId(bilhete.ClientId)).Amount;
            _barramento.Publicar(new BilheteLiquidadoEvento(bilhete.ClientId, bilhete.Id, bilhete.Status.ToString(), bilhete.ValorPago ?? 0m, saldo));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Falha ao publicar o cashout do bilhete {Bilhete}", bilhete.Id);
        }
    }
}
