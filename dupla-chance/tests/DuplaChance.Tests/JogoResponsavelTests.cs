using DuplaChance.Carteira;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Jogo responsavel: autoexclusao e limites do proprio cliente, guardados na Carteira e cobrados no aceite.
public sealed class JogoResponsavelTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 15, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Espera = TimeSpan.FromHours(24);

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly FeedFalso _feed = new();
    private readonly RelogioFixo _relogio = new(T0);
    private readonly WalletService _carteira;
    private readonly ControleJogoService _controles;
    private readonly BetAcceptanceService _servico;
    private readonly ClientId _cliente = new(Guid.NewGuid());
    private int _req;

    public JogoResponsavelTests()
    {
        _carteira = new WalletService(_bancoCarteira.Db);
        _controles = new ControleJogoService(_bancoCarteira.Db, Options.Create(new JogoResponsavelOpcoes { EsperaAfrouxarHoras = 24 }));
        _servico = new BetAcceptanceService(
            _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), _feed,
            new RiskEvaluator(Options.Create(new ParametrosRisco())), _carteira, _relogio,
            controleJogo: _controles);
        _carteira.LiberarCredito(_cliente, new Money(1000m), "credito:inicial");
        _feed.Definir("sel-0", 2.0m, inicio: T0.AddDays(10));
    }

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    private PlacementResult Apostar(decimal valor) => _servico.Apostar(new BetSlipInput(
        _cliente, BetType.Simples,
        [new BetSelectionInput(new FixtureId("jogo-sel-0"), new MarketId("mkt-sel-0"), new SelectionId("sel-0"), 2.0m, 1)],
        new Money(valor), $"req-{++_req}"));

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;

    // ---------- aceite ----------

    [Fact]
    public void Sem_controles_aposta_normalmente()
        => Apostar(500m).Status.Should().Be(PlacementStatus.Aceita);

    [Fact]
    public void Autoexcluido_e_recusado_com_mensagem_clara_e_sem_reservar()
    {
        _controles.Autoexcluir(_cliente.Value, 1, T0);

        var r = Apostar(10m);

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().StartWith(BetAcceptanceService.PrefixoAutoexclusao).And.Contain("17/12/2026 12:00 (horário de Brasília)");
        Saldo().Should().Be(1000m);
    }

    [Fact]
    public void Expirada_a_autoexclusao_volta_a_apostar()
    {
        _controles.Autoexcluir(_cliente.Value, 1, T0);
        _relogio.Agora = T0.AddHours(23).AddMinutes(59);
        Apostar(10m).Status.Should().Be(PlacementStatus.Recusada);

        _relogio.Agora = T0.AddDays(1).AddSeconds(1);

        Apostar(10m).Status.Should().Be(PlacementStatus.Aceita);
    }

    [Fact]
    public void Aposta_acima_do_limite_por_aposta_e_recusada_e_dentro_passa()
    {
        _controles.DefinirLimites(_cliente.Value, 50m, null, 7, T0);

        var acima = Apostar(50.01m);
        acima.Status.Should().Be(PlacementStatus.Recusada);
        acima.Motivo.Should().StartWith(BetAcceptanceService.PrefixoLimitePorAposta).And.Contain("R$ 50,00");

        Apostar(50m).Status.Should().Be(PlacementStatus.Aceita);
    }

    [Fact]
    public void Limite_de_perda_conta_as_apostas_do_periodo_e_libera_quando_a_janela_passa()
    {
        _controles.DefinirLimites(_cliente.Value, null, 100m, 1, T0);
        Apostar(60m).Status.Should().Be(PlacementStatus.Aceita); // aberta: conta como perda possivel

        var estoura = Apostar(50m);
        estoura.Status.Should().Be(PlacementStatus.Recusada);
        estoura.Motivo.Should().StartWith(BetAcceptanceService.PrefixoLimitePerda)
            .And.Contain("R$ 100,00 por dia").And.Contain("disponível agora: R$ 40,00");
        Apostar(40m).Status.Should().Be(PlacementStatus.Aceita);
        Apostar(0.01m).Status.Should().Be(PlacementStatus.Recusada);

        // Janela movel de 1 dia: as apostas de T0 saem da conta.
        _relogio.Agora = T0.AddDays(1).AddMinutes(1);
        Apostar(100m).Status.Should().Be(PlacementStatus.Aceita);
    }

    // ---------- regras do autosservico ----------

    [Fact]
    public void Autoexclusao_so_estende_nunca_encurta()
    {
        var c = new ControleJogo(Guid.NewGuid());
        c.Autoexcluir(30, T0);
        c.Autoexcluir(1, T0.AddHours(1));
        c.AutoexcluidoAte.Should().Be(T0.AddDays(30));

        c.Autoexcluir(30, T0.AddDays(1));
        c.AutoexcluidoAte.Should().Be(T0.AddDays(31));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(365)]
    public void Periodo_de_autoexclusao_fora_da_lista_e_rejeitado(int dias)
        => FluentActions.Invoking(() => new ControleJogo(Guid.NewGuid()).Autoexcluir(dias, T0)).Should().Throw<ArgumentException>();

    [Fact]
    public void Apertar_vale_na_hora_e_afrouxar_so_depois_da_espera()
    {
        var c = new ControleJogo(Guid.NewGuid());
        c.DefinirLimites(100m, 500m, 7, T0, Espera);
        c.Efetivos(T0).Should().Be(((decimal?)100m, (decimal?)500m, 7));

        // Aumentar o por aposta e remover o de perda: fica pendente.
        c.DefinirLimites(300m, null, 7, T0.AddHours(1), Espera);
        c.Efetivos(T0.AddHours(2)).Should().Be(((decimal?)100m, (decimal?)500m, 7));
        c.PendenteVigoraEm.Should().Be(T0.AddHours(25));
        c.Efetivos(T0.AddHours(25)).Should().Be(((decimal?)300m, (decimal?)null, 7));

        // Apertar de novo antes de vencer: vale na hora e o pendente anterior cai.
        c.DefinirLimites(80m, 500m, 7, T0.AddHours(3), Espera);
        c.Efetivos(T0.AddHours(3)).Should().Be(((decimal?)80m, (decimal?)500m, 7));
        c.PendenteVigoraEm.Should().BeNull();
    }

    [Fact]
    public void Limite_de_perda_em_janela_maior_com_o_mesmo_valor_e_aperto()
    {
        var c = new ControleJogo(Guid.NewGuid());
        c.DefinirLimites(null, 200m, 1, T0, Espera);
        c.DefinirLimites(null, 200m, 30, T0, Espera);
        c.Efetivos(T0).Should().Be(((decimal?)null, (decimal?)200m, 30));

        c.DefinirLimites(null, 200m, 7, T0, Espera); // janela menor = afrouxa
        c.Efetivos(T0).Should().Be(((decimal?)null, (decimal?)200m, 30));
        c.Efetivos(T0 + Espera).Should().Be(((decimal?)null, (decimal?)200m, 7));
    }

    [Theory]
    [InlineData(0d, null, 7)]
    [InlineData(-5d, null, 7)]
    [InlineData(null, 0d, 7)]
    [InlineData(null, 100d, 3)]
    public void Limite_invalido_e_rejeitado(double? porAposta, double? perda, int periodo)
        => FluentActions.Invoking(() => new ControleJogo(Guid.NewGuid()).DefinirLimites(
                (decimal?)porAposta, (decimal?)perda, periodo, T0, Espera))
            .Should().Throw<ArgumentException>();

    [Fact]
    public void Servico_aplica_o_pendente_vencido_ao_gravar_e_a_porta_ja_ve_o_efetivo()
    {
        _controles.DefinirLimites(_cliente.Value, 50m, null, 7, T0);
        _controles.DefinirLimites(_cliente.Value, 200m, null, 7, T0.AddHours(1));
        _controles.Obter(_cliente, T0.AddHours(2))!.LimitePorAposta.Should().Be(50m);
        _controles.Obter(_cliente, T0.AddHours(26))!.LimitePorAposta.Should().Be(200m);

        _relogio.Agora = T0.AddHours(26);
        Apostar(150m).Status.Should().Be(PlacementStatus.Aceita);
    }
}
