using DuplaChance.Ingestao;
using DuplaChance.Ingestao.OddsApiIo;
using DuplaChance.Ingestao.Precificacao;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Camada de precificacao: prob. justa + familia + tier da ancora -> odd base (antes do fator global).
public sealed class PrecificacaoTests
{
    private static Precificador P(Action<PrecificacaoOpcoes>? ajuste = null)
    {
        var o = new PrecificacaoOpcoes();
        ajuste?.Invoke(o);
        return new Precificador(Options.Create(o));
    }

    [Theory]
    [InlineData(FamiliaMercado.Resultado3Vias, 0.08)]
    [InlineData(FamiliaMercado.DuplaChance, 0.08)]
    [InlineData(FamiliaMercado.EmpateAnula, 0.08)]
    [InlineData(FamiliaMercado.TotalGols, 0.08)]
    [InlineData(FamiliaMercado.AmbasMarcam, 0.08)]
    [InlineData(FamiliaMercado.Handicap, 0.08)]
    [InlineData(FamiliaMercado.HandicapEuropeu, 0.08)]
    [InlineData(FamiliaMercado.Vencedor2Vias, 0.07)]
    [InlineData(FamiliaMercado.PontosGames, 0.07)]
    [InlineData(FamiliaMercado.Escanteios, 0.12)]
    [InlineData(FamiliaMercado.Cartoes, 0.12)]
    [InlineData(FamiliaMercado.Props, 0.16)]
    [InlineData(FamiliaMercado.Tempo, 0.10)]
    [InlineData(FamiliaMercado.PlacarExato, 0.12)]
    [InlineData(FamiliaMercado.GolsDerivados, 0.10)]
    public void Margens_padrao_por_familia_e_penalidade_de_varejo_de_2_pontos(FamiliaMercado f, double sharp)
    {
        var p = P();
        p.Margem(f, TierAncora.Sharp).Should().Be((decimal)sharp);
        p.Margem(f, TierAncora.Varejo).Should().Be((decimal)sharp + 0.02m);
    }

    [Fact]
    public void Mesma_prob_justa_odd_mais_apertada_no_sharp_e_mais_folgada_no_varejo()
    {
        var p = P();
        var sharp = p.Ofertar(0.5m, FamiliaMercado.Resultado3Vias, TierAncora.Sharp);
        var varejo = p.Ofertar(0.5m, FamiliaMercado.Resultado3Vias, TierAncora.Varejo);
        sharp.Should().Be(1.85m);   // 1 / (0.5 x 1.08) = 1.851 -> 1.85
        varejo.Should().Be(1.81m);  // 1 / (0.5 x 1.10) = 1.818 -> 1.81
        varejo.Should().BeLessThan(sharp);
    }

    [Fact]
    public void Dupla_chance_segue_a_margem_do_1x2_salvo_override_e_overrides_por_tier()
    {
        var p = P(o =>
        {
            o.Margens["Resultado3Vias"] = 0.07m;
            o.MargensVarejo["Escanteios"] = 0.15m;
            o.PenalidadeVarejo = 0.03m;
        });
        p.Margem(FamiliaMercado.DuplaChance, TierAncora.Sharp).Should().Be(0.07m);
        p.Margem(FamiliaMercado.DuplaChance, TierAncora.Varejo).Should().Be(0.10m);
        p.Margem(FamiliaMercado.Escanteios, TierAncora.Varejo).Should().Be(0.15m);
        p.Margem(FamiliaMercado.Escanteios, TierAncora.Sharp).Should().Be(0.12m);

        P(o => o.Margens["DuplaChance"] = 0.04m).Margem(FamiliaMercado.DuplaChance, TierAncora.Sharp).Should().Be(0.04m);
    }

    [Theory]
    [InlineData("1x2", null, FamiliaMercado.Resultado3Vias)]
    [InlineData("dupla_chance", null, FamiliaMercado.DuplaChance)]
    [InlineData("total_gols_2.5", null, FamiliaMercado.TotalGols)]
    [InlineData("handicap_-0.5", Esportes.Futebol, FamiliaMercado.Handicap)]
    [InlineData("handicap_-2.5", Esportes.Basquete, FamiliaMercado.PontosGames)]
    [InlineData("total_pontos_220.5", null, FamiliaMercado.PontosGames)]
    [InlineData("handicap_games_-2.5", Esportes.Tenis, FamiliaMercado.PontosGames)]
    [InlineData("vencedor_partida", null, FamiliaMercado.Vencedor2Vias)]
    [InlineData("escanteios_total_9.5", null, FamiliaMercado.Escanteios)]
    [InlineData("cartoes_handicap_-1.5", null, FamiliaMercado.Cartoes)]
    [InlineData("prop_lebron-james-points_25.5", null, FamiliaMercado.Props)]
    public void Familia_sai_do_tipo_da_casa(string tipo, string? esporte, FamiliaMercado esperada)
        => FamiliasMercado.DoTipo(tipo, esporte).Should().Be(esperada);

    [Fact]
    public void Tier_vem_da_hierarquia_unica_e_varejo_o_resto_e_sharp()
    {
        new Referencia(NivelReferencia.Unica, ["Bet365"], [0.5m, 0.5m], null).Tier.Should().Be(TierAncora.Varejo);
        new Referencia(NivelReferencia.Mediana, ["A", "B"], [0.5m, 0.5m], null).Tier.Should().Be(TierAncora.Sharp);
        new Referencia(NivelReferencia.Exchange, ["Betfair Exchange"], [0.5m, 0.5m], null).Tier.Should().Be(TierAncora.Sharp);
        new Referencia(NivelReferencia.Sharp, ["ON Sharp"], [0.5m, 0.5m], null).Tier.Should().Be(TierAncora.Sharp);
    }

    [Fact]
    public void Registrado_para_qualquer_fonte_com_a_secao_Precificacao()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Precificacao:Margens:TotalGols"] = "0.04",
            ["Precificacao:PenalidadeVarejo"] = "0.01",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        new IngestaoModule().RegistrarServicos(services, config);
        var p = services.BuildServiceProvider().GetRequiredService<IPrecificador>();
        p.Margem(FamiliaMercado.TotalGols, TierAncora.Varejo).Should().Be(0.05m);
    }
}
