using DuplaChance.Carteira;
using DuplaChance.Ingestao;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Aceitacao ponta a ponta pela porta REAL de ingestao (price book semeado pelo feed simulado),
// com carteira, risco e bilhetes reais sobre SQLite em memoria. Nenhum fake de odds aqui.
public sealed class AceitacaoComIngestaoTests : IAsyncLifetime, IDisposable
{
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly PriceBook _book = new();
    private readonly AtualizadorPrecos _atualizador;
    private readonly WalletService _carteira;
    private readonly BetAcceptanceService _aceitacao;
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public AceitacaoComIngestaoTests()
    {
        _atualizador = new AtualizadorPrecos(new FeedSimulado(TimeProvider.System), _book, TimeProvider.System);
        _carteira = new WalletService(_bancoCarteira.Db);
        _aceitacao = new BetAcceptanceService(
            _bancoBilhetes.Db,
            new ContaConsulta(_bancoCarteira.Db),
            new PriceBookOddsPort(_book),
            new RiskEvaluator(Options.Create(new ParametrosRisco())),
            _carteira,
            TimeProvider.System);
    }

    public async Task InitializeAsync()
    {
        await _atualizador.AtualizarPrecosAsync();
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;

    private BetSlipInput Aposta(decimal valor, string requestId, params (string Jogo, string Mercado, string Selecao, decimal Odd)[] s)
        => new(
            _cliente,
            s.Length == 1 ? BetType.Simples : BetType.Multipla,
            s.Select(x => new BetSelectionInput(
                new FixtureId(x.Jogo), new MarketId(x.Mercado), new SelectionId(x.Selecao), x.Odd, 1)).ToList(),
            new Money(valor),
            requestId);

    [Fact]
    public void Aceita_aposta_simples_no_preco_da_casa()
    {
        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 1.85m)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(1.85m);
        r.RetornoPossivel.Should().Be(new Money(185m));
        Saldo().Should().Be(400m);
    }

    [Fact]
    public void Aceita_multipla_entre_jogos_com_o_produto_dos_precos_da_casa()
    {
        var r = _aceitacao.Apostar(Aposta(100m, "req-1",
            ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 1.85m),
            ("pal-sao", "pal-sao:ambas_marcam", "pal-sao:ambas_marcam:sim", 2.00m)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(3.70m);
        r.RetornoPossivel.Should().Be(new Money(370m));
    }

    [Fact]
    public void Recusa_com_odd_mudou_quando_o_cliente_manda_preco_diferente_do_semeado()
    {
        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 2.00m)));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be("odd mudou");
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Ids_de_jogo_e_mercado_divergentes_do_cliente_sao_trocados_pelos_reais()
    {
        // A selecao e do Fla x Cor; o cliente diz que ela e do Gre x Int.
        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("gre-int", "gre-int:1x2", "fla-cor:1x2:casa", 1.85m)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        var selecao = _bancoBilhetes.Db.Bilhetes.Include(b => b.Selecoes).Single().Selecoes.Single();
        selecao.FixtureId.Should().Be("fla-cor");
        selecao.MarketId.Should().Be("fla-cor:1x2");
    }

    [Fact]
    public void Multipla_com_duas_selecoes_do_mesmo_jogo_e_recusada()
    {
        // Os ids de jogo do pedido sao de jogos diferentes, mas as duas selecoes sao do Fla x Cor.
        var r = _aceitacao.Apostar(Aposta(100m, "req-1",
            ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 1.85m),
            ("pal-sao", "pal-sao:ambas_marcam", "fla-cor:ambas_marcam:sim", 1.90m)));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be("seleções do mesmo jogo não podem compor múltipla");
        Saldo().Should().Be(500m);
        _bancoBilhetes.Db.Bilhetes.Should().BeEmpty();
    }

    [Fact]
    public void Recusa_selecao_que_nao_esta_no_book()
    {
        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:goleada", 9.00m)));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be("seleção indisponível");
        Saldo().Should().Be(500m);
    }
}
