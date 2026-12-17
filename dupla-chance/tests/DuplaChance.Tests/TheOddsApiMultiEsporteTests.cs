using DuplaChance.Ingestao;
using DuplaChance.Ingestao.TheOddsApi;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

/// <summary>The Odds API com varios esportes: 24 competicoes, moneyline sem empate, total de pontos e handicap.</summary>
public sealed class TheOddsApiMultiEsporteTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static readonly string[] Sports24 =
    [
        "soccer_epl", "soccer_efl_champ", "soccer_spain_la_liga", "soccer_italy_serie_a", "soccer_germany_bundesliga",
        "soccer_france_ligue_one", "soccer_portugal_primeira_liga", "soccer_netherlands_eredivisie",
        "soccer_belgium_first_div", "soccer_turkey_super_league", "soccer_spl", "soccer_greece_super_league",
        "soccer_uefa_champs_league", "soccer_uefa_europa_league", "soccer_uefa_europa_conference_league",
        "soccer_brazil_campeonato", "soccer_brazil_serie_b", "soccer_argentina_primera_division", "soccer_usa_mls",
        "soccer_conmebol_copa_libertadores", "soccer_conmebol_copa_sudamericana", "soccer_brazil_copa_brasil",
        // Copas nacionais e supercopas
        "soccer_spain_copa_del_rey", "soccer_spain_supercopa", "soccer_fa_cup", "soccer_england_efl_cup",
        "soccer_italy_coppa_italia", "soccer_italy_supercoppa", "soccer_germany_dfb_pokal",
        "soccer_portugal_taca_de_portugal", "soccer_france_coupe_de_france",
        "basketball_nba", "americanfootball_nfl",
    ];

    private static readonly HashSet<string> PaisesDoBandeira = ["Brasil", "Inglaterra", "França", "Itália", "Espanha"];

    private static OaEvento Evento(string sport, string casa, string fora, params OaMercado[] mercados) => new(
        $"ev-{sport}", sport, null, Agora.AddDays(1), casa, fora,
        [new OaBookmaker("casa1", "Casa 1", Agora, mercados)]);

    private static OaMercado H2h(params (string Nome, decimal Odd)[] o)
        => new(TheOddsApiMapeador.MercadoH2h, null, o.Select(x => new OaOutcome(x.Nome, x.Odd, null)).ToList());

    private static OaMercado Totais(params (decimal Linha, decimal Mais, decimal Menos)[] l)
        => new(TheOddsApiMapeador.MercadoTotals, null, l
            .SelectMany(x => new[] { new OaOutcome("Over", x.Mais, x.Linha), new OaOutcome("Under", x.Menos, x.Linha) })
            .ToList());

    private static OaMercado Spreads(params (string Nome, decimal Odd, decimal Linha)[] o)
        => new(TheOddsApiMapeador.MercadoSpreads, null, o.Select(x => new OaOutcome(x.Nome, x.Odd, x.Linha)).ToList());

    private static LoteOdds Montar(OaEvento e, int linhas = 3)
        => TheOddsApiMapeador.MontarLote([e], e.SportKey!, null, Agora, linhas).Lote;

    private static IEnumerable<string> Tipos(LoteOdds l) => l.Mercados.Select(m => m.Tipo);

    // ---------- mapa de competicoes ----------

    [Fact]
    public void As_sport_keys_estao_no_mapa_com_slug_e_id()
    {
        LigasTheOddsApi.Todas.Select(l => l.SportKey).Should().BeEquivalentTo(Sports24);
        LigasTheOddsApi.Todas.Should().OnlyContain(l => !string.IsNullOrWhiteSpace(l.Nome)
            && (l.IdTheSportsDb != null || TheOddsApiTests.SemIdTheSportsDb.Contains(l.SportKey)));
    }

    [Fact]
    public void Pais_so_os_que_o_Bandeira_desenha_e_continentais_e_americanos_sem_pais()
    {
        LigasTheOddsApi.Todas.Where(l => l.Pais != null).Should().OnlyContain(l => PaisesDoBandeira.Contains(l.Pais!));
        LigasTheOddsApi.Todas
            .Where(l => l.SportKey.Contains("uefa") || l.SportKey.Contains("conmebol")
                || l.SportKey.StartsWith("basketball_") || l.SportKey.StartsWith("americanfootball_"))
            .Should().HaveCount(7).And.OnlyContain(l => l.Pais == null);
    }

    // ---------- esporte ----------

    [Theory]
    [InlineData("soccer_epl", Esportes.Futebol)]
    [InlineData("basketball_nba", Esportes.Basquete)]
    [InlineData("americanfootball_nfl", Esportes.FutebolAmericano)]
    [InlineData("baseball_mlb", Esportes.Futebol)] // fora da lista: trata como hoje
    [InlineData(null, Esportes.Futebol)]
    public void Esporte_pelo_prefixo_do_sport_key(string? sport, string esperado)
        => Esportes.DoSportKey(sport).Should().Be(esperado);

    [Fact]
    public void Esporte_do_jogo_sai_do_CompetitionId_e_o_feed_simulado_e_futebol()
    {
        var nba = TheOddsApiMapeador.MapearJogo(Evento("basketball_nba", "Lakers", "Celtics"), "basketball_nba");
        Esportes.DoJogo(nba).Should().Be(Esportes.Basquete);

        var simulado = new Fixture(new FixtureId("fla-cor"), "brasileirao", "Flamengo", "Corinthians", Agora, FixtureStatus.Scheduled);
        Esportes.DoJogo(simulado).Should().Be(Esportes.Futebol);
    }

    // ---------- sem empate (NBA / NFL) ----------

    [Theory]
    [InlineData("basketball_nba")]
    [InlineData("americanfootball_nfl")]
    public void H2h_de_2_vias_vira_Vencedor_so_com_Casa_e_Fora_e_sem_Dupla_chance(string sport)
    {
        var lote = Montar(Evento(sport, "Home", "Away", H2h(("Home", 1.65m), ("Away", 2.30m))));

        var mercado = lote.Mercados.Should().ContainSingle().Subject;
        mercado.Tipo.Should().Be("vencedor");
        mercado.Nome.Should().Be("Vencedor");
        lote.Selecoes.Select(s => (s.Id.Value, s.Rotulo)).Should().Equal(
            ($"oa-ev-{sport}:vencedor:casa", "Home"), ($"oa-ev-{sport}:vencedor:fora", "Away"));
        lote.Precos.Select(p => p.Odd).Should().Equal(1.65m, 2.30m);
    }

    [Fact]
    public void H2h_sem_empate_com_Draw_inesperado_fica_de_fora()
    {
        var lote = Montar(Evento("americanfootball_nfl", "Home", "Away",
            H2h(("Home", 1.65m), ("Draw", 40m), ("Away", 2.30m))));

        lote.Mercados.Should().BeEmpty();
        lote.Jogos.Should().BeEmpty(); // sem nenhum mercado, o jogo nao entra na vitrine
    }

    [Fact]
    public void Futebol_continua_exigindo_o_empate_no_h2h()
    {
        var lote = Montar(Evento("soccer_epl", "Arsenal", "Chelsea", H2h(("Arsenal", 1.65m), ("Chelsea", 2.30m))));

        lote.Mercados.Should().BeEmpty();
    }

    [Fact]
    public void Futebol_segue_com_1x2_e_dupla_chance()
    {
        var lote = Montar(Evento("soccer_brazil_campeonato", "Flamengo", "Corinthians",
            H2h(("Flamengo", 1.85m), ("Draw", 3.40m), ("Corinthians", 4.50m))));

        Tipos(lote).Should().Equal("1x2", "dupla_chance");
        lote.Selecoes.Should().HaveCount(6);
    }

    [Fact]
    public void Total_de_pontos_centra_na_linha_mais_equilibrada_e_nao_em_2_5()
    {
        var lote = Montar(Evento("basketball_nba", "Home", "Away",
            H2h(("Home", 1.65m), ("Away", 2.30m)),
            Totais((218.5m, 1.70m, 2.15m), (219.5m, 1.80m, 2.00m), (220.5m, 1.91m, 1.91m),
                (221.5m, 2.00m, 1.80m), (222.5m, 2.15m, 1.70m))));

        Tipos(lote).Should().Equal("vencedor", "total_pontos_219.5", "total_pontos_220.5", "total_pontos_221.5");
        lote.Mercados.Single(m => m.Tipo == "total_pontos_220.5").Nome.Should().Be("Total de pontos 220.5");
        lote.Selecoes.Where(s => s.MarketId.Value.EndsWith("total_pontos_220.5")).Select(s => s.Rotulo)
            .Should().Equal("Mais de 220.5", "Menos de 220.5");
    }

    [Fact]
    public void Linha_principal_unica_da_NFL_vira_um_total_de_pontos()
    {
        var lote = Montar(Evento("americanfootball_nfl", "Home", "Away",
            H2h(("Home", 1.65m), ("Away", 2.30m)), Totais((44.5m, 1.91m, 1.91m))));

        Tipos(lote).Should().Equal("vencedor", "total_pontos_44.5");
    }

    [Fact]
    public void Futebol_mantem_Total_de_gols_perto_de_2_5()
    {
        var lote = Montar(Evento("soccer_epl", "Arsenal", "Chelsea",
            H2h(("Arsenal", 1.65m), ("Draw", 3.80m), ("Chelsea", 5.00m)),
            Totais((1.5m, 1.30m, 3.40m), (2.5m, 1.90m, 1.90m), (3.5m, 3.10m, 1.36m), (5.5m, 9m, 1.05m))), linhas: 3);

        Tipos(lote).Should().Equal("1x2", "dupla_chance", "total_gols_1.5", "total_gols_2.5", "total_gols_3.5");
    }

    // ---------- handicap (spreads) ----------

    [Fact]
    public void Spreads_vira_Handicap_com_a_linha_de_cada_time()
    {
        var lote = Montar(Evento("basketball_nba", "Lakers", "Celtics",
            H2h(("Lakers", 1.65m), ("Celtics", 2.30m)),
            Spreads(("Lakers", 1.91m, -4.5m), ("Celtics", 1.91m, 4.5m))));

        var handicap = lote.Mercados.Single(m => m.Tipo.StartsWith("handicap_"));
        handicap.Tipo.Should().Be("handicap_-4.5");
        handicap.Nome.Should().Be("Handicap (Lakers -4.5)");
        lote.Selecoes.Where(s => s.MarketId == handicap.Id).Select(s => (s.Id.Value, s.Rotulo)).Should().Equal(
            ("oa-ev-basketball_nba:handicap_-4.5:casa", "Lakers -4.5"),
            ("oa-ev-basketball_nba:handicap_-4.5:fora", "Celtics +4.5"));
    }

    [Fact]
    public void Handicap_tambem_no_futebol_quando_vem_e_par_incompleto_e_pulado()
    {
        var lote = Montar(Evento("soccer_epl", "Arsenal", "Chelsea",
            H2h(("Arsenal", 1.65m), ("Draw", 3.80m), ("Chelsea", 5.00m)),
            Spreads(("Arsenal", 1.95m, -0.75m), ("Chelsea", 1.87m, 0.75m), ("Arsenal", 2.60m, -1.5m))));

        Tipos(lote).Should().Equal("1x2", "dupla_chance", "handicap_-0.75");
        lote.Selecoes.Where(s => s.MarketId.Value.EndsWith("handicap_-0.75")).Select(s => s.Rotulo)
            .Should().Equal("Arsenal -0.75", "Chelsea +0.75");
    }

    [Fact]
    public void Handicap_pega_as_N_linhas_mais_equilibradas_em_ordem_crescente()
    {
        var spreads = Spreads(
            ("H", 1.50m, -2.5m), ("A", 2.60m, 2.5m),
            ("H", 1.80m, -3.5m), ("A", 2.00m, 3.5m),
            ("H", 1.91m, -4.5m), ("A", 1.91m, 4.5m),
            ("H", 2.05m, -5.5m), ("A", 1.78m, 5.5m));

        // Diferencas: -2.5 -> 1.10, -3.5 -> 0.20, -4.5 -> 0, -5.5 -> 0.27: as 2 mais equilibradas sao -4.5 e -3.5.
        TheOddsApiMapeador.LinhasHandicap(spreads, "H", "A", 2).Select(x => x.Linha).Should().Equal(-4.5m, -3.5m);
    }

    [Fact]
    public void Feed_monta_NBA_e_futebol_no_mesmo_lote_com_esporte_certo()
    {
        var nba = TheOddsApiMapeador.MontarLote(
            [Evento("basketball_nba", "Lakers", "Celtics", H2h(("Lakers", 1.65m), ("Celtics", 2.30m)))],
            "basketball_nba", null, Agora).Lote;

        nba.Jogos.Should().ContainSingle().Which.Liga.Should().Be("NBA");
        Esportes.DoJogo(nba.Jogos[0]).Should().Be(Esportes.Basquete);
    }
}
