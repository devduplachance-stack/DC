using DuplaChance.Carteira;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Semana 3: liquidacao de bilhete. Os bilhetes nascem pelo fluxo real de aceitacao (feed falso),
// com a WalletService real sobre o SQLite em memoria. Todo teste parte de R$ 500 liberados e uma
// aposta de R$ 100, entao o saldo antes da liquidacao e sempre R$ 400.
public sealed class LiquidacaoTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 11, 15, 18, 0, 0, TimeSpan.Zero);

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly FeedFalso _feed = new();
    private readonly WalletService _carteira;
    private readonly BetAcceptanceService _aceitacao;
    private readonly LiquidacaoService _liquidacao;
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public LiquidacaoTests()
    {
        _carteira = new WalletService(_bancoCarteira.Db);
        _aceitacao = new BetAcceptanceService(
            _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), _feed,
            new RiskEvaluator(Options.Create(new ParametrosRisco())), _carteira, TimeProvider.System);
        _liquidacao = new LiquidacaoService(_bancoBilhetes.Db, _carteira);
    }

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;
    private int Lancamentos() => _bancoCarteira.Db.Lancamentos.Count(x => x.ClientId == _cliente.Value);
    private Bilhete Bilhete(Guid id) => _bancoBilhetes.Db.Bilhetes.Single(b => b.Id == id);

    /// <summary>Libera 500 e aposta 100 nas selecoes "sel-0", "sel-1"... com as odds dadas.</summary>
    private Guid BilheteAberto(params decimal[] odds)
    {
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
        for (var i = 0; i < odds.Length; i++)
            _feed.Definir($"sel-{i}", odds[i]);

        var r = _aceitacao.Apostar(new BetSlipInput(
            _cliente,
            odds.Length == 1 ? BetType.Simples : BetType.Multipla,
            odds.Select((odd, i) => new BetSelectionInput(
                new FixtureId($"jogo-{i}"), new MarketId($"mkt-{i}"), new SelectionId($"sel-{i}"), odd, 1)).ToList(),
            new Money(100m),
            "req-1"));

        r.Status.Should().Be(PlacementStatus.Aceita);
        Saldo().Should().Be(400m);
        return r.BetId!.Value.Value;
    }

    /// <summary>Resultados na ordem das selecoes: "sel-0", "sel-1"...</summary>
    private static Dictionary<SelectionId, SettlementResult> Resultados(params SettlementResult[] resultados)
        => resultados.Select((r, i) => (Id: new SelectionId($"sel-{i}"), r)).ToDictionary(x => x.Id, x => x.r);

    [Fact]
    public void Simples_que_ganha_vira_Ganho_e_credita_valor_vezes_odd()
    {
        var id = BilheteAberto(2.5m);

        var r = _liquidacao.LiquidarBilhete(id, Resultados(SettlementResult.Won), Agora);

        r.Liquidou.Should().BeTrue();
        r.Status.Should().Be(StatusBilhete.Ganho);
        r.PremioCreditado.Should().Be(250m);
        Saldo().Should().Be(650m);
        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(id).LiquidadoEm.Should().Be(Agora);
    }

    [Fact]
    public void Simples_que_perde_vira_Perdido_sem_lancamento_novo()
    {
        var id = BilheteAberto(2.5m);
        var lancamentosAntes = Lancamentos();

        var r = _liquidacao.LiquidarBilhete(id, Resultados(SettlementResult.Lost), Agora);

        r.Liquidou.Should().BeTrue();
        r.Status.Should().Be(StatusBilhete.Perdido);
        r.PremioCreditado.Should().Be(0m);
        Saldo().Should().Be(400m);
        Lancamentos().Should().Be(lancamentosAntes);
        Bilhete(id).Status.Should().Be(StatusBilhete.Perdido);
        Bilhete(id).LiquidadoEm.Should().Be(Agora);
    }

    [Fact]
    public void Multipla_com_todas_ganhando_credita_valor_vezes_produto_das_odds()
    {
        var id = BilheteAberto(2.0m, 1.5m, 3.0m); // odd total 9

        var r = _liquidacao.LiquidarBilhete(
            id, Resultados(SettlementResult.Won, SettlementResult.Won, SettlementResult.Won), Agora);

        r.Status.Should().Be(StatusBilhete.Ganho);
        r.PremioCreditado.Should().Be(900m);
        Saldo().Should().Be(1300m);
    }

    [Fact]
    public void Multipla_com_uma_perdendo_vira_Perdido_sem_premio()
    {
        var id = BilheteAberto(2.0m, 1.5m, 3.0m);
        var lancamentosAntes = Lancamentos();

        var r = _liquidacao.LiquidarBilhete(
            id, Resultados(SettlementResult.Won, SettlementResult.Lost, SettlementResult.Won), Agora);

        r.Status.Should().Be(StatusBilhete.Perdido);
        r.PremioCreditado.Should().Be(0m);
        Saldo().Should().Be(400m);
        Lancamentos().Should().Be(lancamentosAntes);
    }

    [Fact]
    public void Liquidar_o_mesmo_bilhete_ganho_duas_vezes_credita_uma_vez_so()
    {
        var id = BilheteAberto(2.5m);
        _liquidacao.LiquidarBilhete(id, Resultados(SettlementResult.Won), Agora);

        var segunda = _liquidacao.LiquidarBilhete(id, Resultados(SettlementResult.Won), Agora.AddHours(1));

        segunda.Liquidou.Should().BeFalse();
        segunda.Status.Should().Be(StatusBilhete.Ganho);
        Saldo().Should().Be(650m);
        Bilhete(id).LiquidadoEm.Should().Be(Agora);
    }

    [Fact]
    public void Liquidar_bilhete_ja_liquidado_nao_faz_nada_mesmo_com_outro_resultado()
    {
        var id = BilheteAberto(2.5m);
        _liquidacao.LiquidarBilhete(id, Resultados(SettlementResult.Lost), Agora);

        // Chega um resultado diferente depois: o bilhete ja esta Perdido e fica como esta.
        var r = _liquidacao.LiquidarBilhete(id, Resultados(SettlementResult.Won), Agora.AddHours(1));

        r.Liquidou.Should().BeFalse();
        r.Status.Should().Be(StatusBilhete.Perdido);
        r.LiquidadoEm.Should().Be(Agora);
        Saldo().Should().Be(400m);
    }

    [Fact]
    public void Resultado_faltando_ou_nao_suportado_nao_liquida()
    {
        var id = BilheteAberto(2.0m, 1.5m);

        var faltando = () => _liquidacao.LiquidarBilhete(id, Resultados(SettlementResult.Won), Agora);
        var pendente = () => _liquidacao.LiquidarBilhete(
            id, Resultados(SettlementResult.Won, SettlementResult.Pending), Agora);

        faltando.Should().Throw<ArgumentException>();
        pendente.Should().Throw<NotSupportedException>();
        Bilhete(id).Status.Should().Be(StatusBilhete.Aberto);
        Saldo().Should().Be(400m);
    }
}
