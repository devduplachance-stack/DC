using DuplaChance.Ingestao;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// O feed simulado: ids legiveis e coerentes (selecao -> mercado -> jogo) e precos plausiveis:
// dupla chance mais barata que o 1X2, linhas de gols em ordem, margem de casa na faixa esperada.
public sealed class FeedSimuladoTests
{
    private static readonly LoteOdds Lote =
        new FeedSimulado(TimeProvider.System).BuscarAsync().GetAwaiter().GetResult();

    private static decimal Odd(string selecao) => Lote.Precos.Single(p => p.SelectionId.Value == selecao).Odd;

    public static TheoryData<string> Jogos()
    {
        var dados = new TheoryData<string>();
        foreach (var j in Lote.Jogos) dados.Add(j.Id.Value);
        return dados;
    }

    [Fact]
    public void Oito_jogos_com_ids_legiveis()
    {
        Lote.Jogos.Select(f => f.Id.Value).Should().BeEquivalentTo(
            "fla-cor", "pal-sao", "gre-int", "cam-cru", "ars-che", "for-cea", "bot-flu", "liv-mci");
        Lote.Jogos.Single(f => f.Id.Value == "cam-cru").Should().Match<Fixture>(f => f.Mandante == "Atlético-MG" && f.Visitante == "Cruzeiro");
    }

    [Theory]
    [MemberData(nameof(Jogos))]
    public void Todo_jogo_tem_os_metadados_do_API_Football_e_os_escudos_reais(string jogo)
    {
        var f = Lote.Jogos.Single(x => x.Id.Value == jogo);

        new[] { f.Liga, f.Pais, f.Rodada, f.Estadio, f.Cidade, f.Arbitro, f.ArbitroPais }
            .Should().NotContain(v => string.IsNullOrWhiteSpace(v));
        f.ArbitroPais.Should().MatchRegex("^[A-Z]{3}$");
        // Escudos servidos pela propria API (cache sob demanda); a liga fica no monograma.
        f.MandanteLogoUrl.Should().MatchRegex("^/api/escudos/[a-z0-9]+(-[a-z0-9]+)*$");
        f.VisitanteLogoUrl.Should().MatchRegex("^/api/escudos/[a-z0-9]+(-[a-z0-9]+)*$");
        f.LigaLogoUrl.Should().BeNull();
    }

    [Fact]
    public void Escudos_apontam_para_o_slug_do_nome_do_time()
    {
        var fla = Lote.Jogos.Single(f => f.Id.Value == "fla-cor");
        fla.MandanteLogoUrl.Should().Be("/api/escudos/flamengo");
        fla.VisitanteLogoUrl.Should().Be("/api/escudos/corinthians");

        Lote.Jogos.Single(f => f.Id.Value == "pal-sao").VisitanteLogoUrl.Should().Be("/api/escudos/sao-paulo");
        Lote.Jogos.Single(f => f.Id.Value == "cam-cru").MandanteLogoUrl.Should().Be("/api/escudos/atletico-mg");
        Lote.Jogos.Single(f => f.Id.Value == "liv-mci").VisitanteLogoUrl.Should().Be("/api/escudos/manchester-city");
    }

    [Fact]
    public void Tem_mais_de_uma_liga_para_o_front_agrupar()
    {
        var ligas = Lote.Jogos.GroupBy(f => (f.Pais, f.Liga)).ToDictionary(g => g.Key, g => g.Count());

        ligas.Should().BeEquivalentTo(new Dictionary<(string?, string?), int>
        {
            [("Brasil", "Brasileirão Série A")] = 6,
            [("Inglaterra", "Premier League")] = 2,
        });
        // A competicao interna acompanha a liga.
        Lote.Jogos.Where(f => f.Liga == "Premier League").Should().OnlyContain(f => f.CompetitionId == "simulado:soccer_epl");
        Lote.Jogos.Where(f => f.Pais == "Brasil").Should().OnlyContain(f => f.CompetitionId == "simulado:soccer_brazil_campeonato");
    }

    [Fact]
    public void Precos_ja_conhecidos_continuam_os_mesmos()
    {
        // Os outros testes e o front contam com estes.
        Odd("fla-cor:1x2:casa").Should().Be(1.85m);
        Odd("pal-sao:ambas_marcam:sim").Should().Be(2.00m);
    }

    [Fact]
    public void Vinculos_selecao_mercado_jogo_sao_coerentes_e_os_ids_seguem_o_padrao()
    {
        var mercados = Lote.Mercados.ToDictionary(m => m.Id);
        var jogos = Lote.Jogos.Select(f => f.Id).ToHashSet();

        Lote.Selecoes.Should().AllSatisfy(s =>
        {
            var mercado = mercados[s.MarketId];
            jogos.Should().Contain(mercado.FixtureId);
            s.Id.Value.Should().StartWith(mercado.Id.Value + ":");
            mercado.Id.Value.Should().StartWith(mercado.FixtureId.Value + ":");
        });
        Lote.Precos.Select(p => p.SelectionId).Should().BeEquivalentTo(Lote.Selecoes.Select(s => s.Id));
        Lote.Selecoes.Select(s => s.Id).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [MemberData(nameof(Jogos))]
    public void Cada_jogo_tem_os_sete_mercados(string jogo)
    {
        Lote.Mercados.Where(m => m.FixtureId.Value == jogo).Select(m => m.Id.Value).Should().BeEquivalentTo(
            $"{jogo}:1x2", $"{jogo}:dupla_chance", $"{jogo}:ambas_marcam",
            $"{jogo}:total_gols_1.5", $"{jogo}:total_gols_2.5", $"{jogo}:total_gols_3.5", $"{jogo}:faixa_gols");
    }

    [Theory]
    [MemberData(nameof(Jogos))]
    public void Dupla_chance_e_mais_barata_que_as_odds_do_1X2_que_ela_cobre(string jogo)
    {
        decimal casa = Odd($"{jogo}:1x2:casa"), empate = Odd($"{jogo}:1x2:empate"), fora = Odd($"{jogo}:1x2:fora");

        Odd($"{jogo}:dupla_chance:1x").Should().BeLessThan(Math.Min(casa, empate));
        Odd($"{jogo}:dupla_chance:12").Should().BeLessThan(Math.Min(casa, fora));
        Odd($"{jogo}:dupla_chance:x2").Should().BeLessThan(Math.Min(empate, fora));
        Lote.Precos.Where(p => p.SelectionId.Value.StartsWith($"{jogo}:dupla_chance:")).Should().OnlyContain(p => p.Odd > 1.01m);
    }

    [Theory]
    [MemberData(nameof(Jogos))]
    public void Linhas_de_gols_sao_coerentes(string jogo)
    {
        // Quanto mais alta a linha, mais caro o "mais" e mais barato o "menos".
        Odd($"{jogo}:total_gols_1.5:mais").Should().BeLessThan(Odd($"{jogo}:total_gols_2.5:mais"));
        Odd($"{jogo}:total_gols_2.5:mais").Should().BeLessThan(Odd($"{jogo}:total_gols_3.5:mais"));
        Odd($"{jogo}:total_gols_1.5:menos").Should().BeGreaterThan(Odd($"{jogo}:total_gols_2.5:menos"));
        Odd($"{jogo}:total_gols_2.5:menos").Should().BeGreaterThan(Odd($"{jogo}:total_gols_3.5:menos"));
    }

    [Theory]
    [MemberData(nameof(Jogos))]
    public void Mercados_de_resultado_exclusivo_tem_margem_de_casa_plausivel(string jogo)
    {
        // Soma das probabilidades implicitas - 1 = margem. Dupla chance fica de fora: as opcoes se sobrepoem.
        foreach (var tipo in new[] { "1x2", "ambas_marcam", "total_gols_1.5", "total_gols_2.5", "total_gols_3.5", "faixa_gols" })
        {
            var margem = Lote.Precos.Where(p => p.SelectionId.Value.StartsWith($"{jogo}:{tipo}:")).Sum(p => 1 / p.Odd) - 1;
            margem.Should().BeInRange(0.02m, 0.10m, $"{jogo}:{tipo}");
        }
    }
}
