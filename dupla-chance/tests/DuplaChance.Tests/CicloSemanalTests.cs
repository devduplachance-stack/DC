using DuplaChance.Carteira;
using DuplaChance.Ingestao;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Regressao do ciclo inteiro, no nivel de servico e tudo real: feed simulado -> price book ->
// aceitacao -> carteira -> liquidacao -> fechamento. So o relogio e controlado pelo teste.
public sealed class CicloSemanalTests : IDisposable
{
    // Semana de segunda 16/11 a domingo 22/11/2026, corte as 23:59 de Brasilia.
    private static readonly DateTimeOffset Corte = new(2026, 11, 22, 23, 59, 0, TimeSpan.FromHours(-3));
    private static readonly DateTimeOffset Inicio = Corte.AddDays(-7);

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly RelogioFixo _relogio = new(Corte.AddDays(-6)); // segunda-feira

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    [Fact]
    public async Task Semana_completa_credito_aposta_liquidacao_e_fechamento()
    {
        var book = new PriceBook(_relogio);
        await new AtualizadorPrecos(new FeedSimulado(_relogio), book, _relogio).AtualizarPrecosAsync();

        var carteira = new WalletService(_bancoCarteira.Db, _relogio);
        var aceitacao = new BetAcceptanceService(
            _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), new PriceBookOddsPort(book, new AjusteOddsFixo()),
            new RiskEvaluator(Options.Create(new ParametrosRisco())), carteira, _relogio);
        var liquidacao = new LiquidacaoService(_bancoBilhetes.Db, carteira);
        var fechamento = new FechamentoService(_bancoCarteira.Db, new BilheteConsulta(_bancoBilhetes.Db));
        var cliente = new ClientId(Guid.NewGuid());

        // Segunda: o gerente libera R$ 500.
        carteira.LiberarCredito(cliente, new Money(500m), "credito:seg");
        carteira.SaldoDisponivel(cliente).Amount.Should().Be(500m);

        // Quarta, 11:59 de Brasilia: R$ 100 no Flamengo a 1,85 (o Fla x Cor e na quarta as 16h; depois
        // do inicio a aposta seria recusada: "jogo já começou").
        _relogio.Agora = Corte.AddDays(-4).AddHours(-12);
        var aposta = aceitacao.Apostar(new BetSlipInput(
            cliente, BetType.Simples,
            new List<BetSelectionInput>
            {
                new(new FixtureId("fla-cor"), new MarketId("fla-cor:1x2"), new SelectionId("fla-cor:1x2:casa"), 1.85m, 1),
            },
            new Money(100m), "req-quarta"));

        aposta.Status.Should().Be(PlacementStatus.Aceita);
        aposta.RetornoPossivel.Should().Be(new Money(185m));
        carteira.SaldoDisponivel(cliente).Amount.Should().Be(400m);

        // Sabado: o Flamengo ganha.
        var sabado = Corte.AddDays(-1);
        _relogio.Agora = sabado;
        var liquidado = liquidacao.LiquidarBilhete(
            aposta.BetId!.Value.Value,
            new Dictionary<SelectionId, SettlementResult> { [new SelectionId("fla-cor:1x2:casa")] = SettlementResult.Won },
            sabado);

        liquidado.Status.Should().Be(StatusBilhete.Ganho);
        liquidado.PremioCreditado.Should().Be(185m);
        carteira.SaldoDisponivel(cliente).Amount.Should().Be(585m);

        // Domingo 23:59: fechamento. Lucro de 85 pago por Pix; o credito nao usado expira.
        _relogio.Agora = Corte.AddMinutes(1);
        var semana = fechamento.FecharSemana(cliente, Inicio, Corte);

        semana.Fechou.Should().BeTrue();
        semana.ResultadoSemana.Should().Be(85m);
        semana.APagar.Should().Be(85m);
        semana.SomaAbertos.Should().Be(0m);
        semana.SaldoAposCorte.Should().Be(0m);
        semana.PendenciaCriada.Should().BeNull();
        semana.NovoEstado.Should().Be(EstadoConta.Ativa);

        carteira.SaldoDisponivel(cliente).Amount.Should().Be(0m);
        _bancoCarteira.Db.Pendencias.Should().BeEmpty();
        _bancoCarteira.Db.Fechamentos.Should().ContainSingle().Which.APagar.Should().Be(85m);

        // Rodar de novo nao paga de novo.
        fechamento.FecharSemana(cliente, Inicio, Corte).Fechou.Should().BeFalse();
        carteira.SaldoDisponivel(cliente).Amount.Should().Be(0m);
    }

    [Theory]
    [InlineData("2026-11-17T09:00:00-03:00", "2026-11-22T23:59:00-03:00")] // terca: o domingo que vem
    [InlineData("2026-11-22T23:58:00-03:00", "2026-11-22T23:59:00-03:00")] // domingo antes do corte
    [InlineData("2026-11-23T00:30:00-03:00", "2026-11-29T23:59:00-03:00")] // domingo depois do corte: semana nova
    [InlineData("2026-11-23T02:30:00+00:00", "2026-11-22T23:59:00-03:00")] // instante em UTC ainda e domingo em Brasilia
    public void Semana_corrente_termina_no_proximo_domingo_23_59_de_Brasilia(string agora, string corteEsperado)
    {
        var (inicio, corte) = FechamentoService.SemanaCorrente(DateTimeOffset.Parse(agora));

        corte.Should().Be(DateTimeOffset.Parse(corteEsperado));
        inicio.Should().Be(corte.AddDays(-7));
    }
}
