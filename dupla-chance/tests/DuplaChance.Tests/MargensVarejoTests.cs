using DuplaChance.Ingestao.Precificacao;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Margens de varejo real: a prob. justa (de-vig sharp) segue a referencia; so a margem em cima subiu.
public sealed class MargensVarejoTests
{
    private static Precificador P(decimal? coefSkew = null)
    {
        var o = new PrecificacaoOpcoes();
        if (coefSkew is { } c) o.CoefSkewFavoritoAzarao = c;
        return new Precificador(Options.Create(o));
    }

    private static readonly decimal[] Jogo1x2 = [0.45m, 0.28m, 0.27m];

    private static decimal Overround(Precificador p, decimal[] justas, FamiliaMercado f, TierAncora t)
        => justas.Sum(q => 1m / p.Ofertar(q, f, t)) - 1m;

    [Fact]
    public void Um_1x2_com_prob_justa_conhecida_sai_com_overround_de_10_pct_no_varejo_e_8_no_sharp()
    {
        // Sem skew: margem plana -> overround = margem do tier (+ o arredondamento para baixo das odds, a favor da casa).
        var plano = P(0m);
        Overround(plano, Jogo1x2, FamiliaMercado.Resultado3Vias, TierAncora.Varejo).Should().BeInRange(0.10m, 0.105m);
        Overround(plano, Jogo1x2, FamiliaMercado.Resultado3Vias, TierAncora.Sharp).Should().BeInRange(0.08m, 0.085m);

        // Com o skew default (azarao paga um pouco mais): ~10%, no maximo uns 2 pontos acima.
        var padrao = P();
        Overround(padrao, Jogo1x2, FamiliaMercado.Resultado3Vias, TierAncora.Varejo).Should().BeInRange(0.10m, 0.12m);

        // Odds concretas (varejo, skew default): 0.45 -> 2.01, 0.28 -> 3.22, 0.27 -> 3.33 (overround ~10,8%).
        Jogo1x2.Select(q => padrao.Ofertar(q, FamiliaMercado.Resultado3Vias, TierAncora.Varejo))
            .Should().Equal(2.01m, 3.22m, 3.33m);
    }

    [Theory]
    [InlineData(FamiliaMercado.DuplaChance)]
    [InlineData(FamiliaMercado.EmpateAnula)]
    public void Dupla_chance_e_empate_anula_seguem_os_10_pct_do_1x2_no_varejo(FamiliaMercado f)
        => P().Margem(f, TierAncora.Varejo).Should().Be(0.10m);

    [Theory]
    [InlineData(FamiliaMercado.TotalGols, 0.08, 0.10)]
    [InlineData(FamiliaMercado.Handicap, 0.08, 0.10)]
    [InlineData(FamiliaMercado.AmbasMarcam, 0.08, 0.10)]
    [InlineData(FamiliaMercado.Escanteios, 0.12, 0.14)]
    [InlineData(FamiliaMercado.Cartoes, 0.12, 0.14)]
    [InlineData(FamiliaMercado.PlacarExato, 0.12, 0.14)]
    [InlineData(FamiliaMercado.GolsDerivados, 0.10, 0.12)]
    public void Tiers_de_varejo_real_por_familia(FamiliaMercado f, double sharp, double varejo)
    {
        P().Margem(f, TierAncora.Sharp).Should().Be((decimal)sharp);
        P().Margem(f, TierAncora.Varejo).Should().Be((decimal)varejo);
    }

    public static IEnumerable<object[]> Tiers() => Enum.GetValues<TierAncora>().Select(t => new object[] { t });

    [Theory]
    [MemberData(nameof(Tiers))]
    public void Escada_coerente_eficiente_principal_secundario_soft_softest(TierAncora t)
    {
        var p = P();
        // Degraus: cada familia do degrau tem a mesma margem; os degraus sobem estritamente.
        FamiliaMercado[][] escada =
        [
            [FamiliaMercado.Vencedor2Vias, FamiliaMercado.PontosGames],                       // eficiente
            [FamiliaMercado.Resultado3Vias, FamiliaMercado.DuplaChance, FamiliaMercado.EmpateAnula,
             FamiliaMercado.TotalGols, FamiliaMercado.Handicap, FamiliaMercado.AmbasMarcam],  // principal
            [FamiliaMercado.Tempo],                                                           // secundario
            [FamiliaMercado.Escanteios, FamiliaMercado.Cartoes],                              // soft
            [FamiliaMercado.Props],                                                           // softest
        ];
        var degraus = escada.Select(d => d.Select(f => p.Margem(f, t)).Distinct().Should().ContainSingle().Subject).ToList();
        degraus.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();

        // Valores do sharp: 7 < 8 < 10 < 12 < 16 (varejo: +2 pontos em cada degrau). Props dentro de ~15-18%.
        degraus.Should().Equal(new[] { 0.07m, 0.08m, 0.10m, 0.12m, 0.16m }.Select(m => t == TierAncora.Varejo ? m + 0.02m : m));
        if (t == TierAncora.Sharp) degraus[^1].Should().BeInRange(0.15m, 0.18m);
    }

    [Fact]
    public void A_escada_vale_tambem_na_margem_efetiva_e_na_odd_ofertada_para_a_mesma_prob()
    {
        var p = P();
        foreach (var q in new[] { 0.2m, 0.5m, 0.8m })
        {
            FamiliaMercado[] ordem = [FamiliaMercado.Vencedor2Vias, FamiliaMercado.Resultado3Vias, FamiliaMercado.Tempo,
                FamiliaMercado.Escanteios, FamiliaMercado.Props];
            ordem.Select(f => p.MargemEfetiva(q, f, TierAncora.Sharp)).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
            // Mais margem = odd menor (ou igual, pelo arredondamento em 2 casas).
            ordem.Select(f => p.Ofertar(q, f, TierAncora.Sharp)).Should().BeInDescendingOrder();
        }
    }

    public static IEnumerable<object[]> FamiliasETiers()
        => Enum.GetValues<FamiliaMercado>().SelectMany(f => Enum.GetValues<TierAncora>().Select(t => new object[] { f, t }));

    // Ate p = 0.99: acima disso a justa (1/p) fica abaixo da OddMinima 1.01, e o piso prevalece (comportamento anterior).
    private static IEnumerable<decimal> Grade() => Enumerable.Range(1, 99).Select(i => i / 100m);

    [Theory]
    [MemberData(nameof(FamiliasETiers))]
    public void Skew_favorito_azarao_segue_monotono_margem_cai_e_odd_cai_com_a_prob(FamiliaMercado f, TierAncora t)
    {
        var p = P();
        var grade = Grade().ToList();
        var margens = grade.Select(q => p.MargemEfetiva(q, f, t)).ToList();
        margens.Should().BeInDescendingOrder("azarao paga mais margem que o favorito");
        margens[0].Should().BeGreaterThan(margens[^1]);
        margens.Should().OnlyContain(m => m >= p.Margem(f, t) / 2m, "piso = metade do tier");
        p.MargemEfetiva(0.5m, f, t).Should().Be(p.Margem(f, t), "em p = 0.5 vale a margem do tier");

        grade.Select(q => p.Ofertar(q, f, t)).Should().BeInDescendingOrder();
    }

    [Theory]
    [MemberData(nameof(FamiliasETiers))]
    public void Nenhuma_odd_fica_acima_da_justa(FamiliaMercado f, TierAncora t)
    {
        foreach (var coef in new decimal?[] { null, 0m, 0.03m })
        {
            var p = P(coef);
            foreach (var q in Grade())
                p.Ofertar(q, f, t).Should().BeLessThanOrEqualTo(1m / q, $"p = {q}, coef = {coef}");
        }
    }
}
