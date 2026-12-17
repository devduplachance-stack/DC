using DuplaChance.Ingestao;
using DuplaChance.Ingestao.Vitrine;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// Catalogo da vitrine (por ciclo do book): contagens por esporte, ligas (populares e todas), destaque e busca.
public sealed class CatalogoVitrineTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private readonly PriceBook _book = new(new RelogioFixo(Agora));

    private void Jogo(string id, string sportKey, int horas, string casa, string fora, string? liga = null, string? pais = null,
        bool comOdd = true, FixtureStatus status = FixtureStatus.Scheduled)
    {
        var f = new FixtureId(id);
        var mid = new MarketId($"{id}:1x2");
        var sid = new SelectionId($"{id}:1x2:casa");
        _book.Atualizar(new LoteOdds(
            [new Fixture(f, $"odds-api-io:{sportKey}", casa, fora, Agora.AddHours(horas), status, liga, pais)],
            [new Market(mid, f, "1x2", "Resultado", PriceState.Open)],
            [new Selection(sid, mid, casa)],
            comOdd ? [new Price(sid, 1.9m, PriceState.Open, 1, Agora)] : []), Agora);
    }

    private CatalogoVitrine Catalogo(params string[] principais)
        => new(_book, new VitrineOpcoes { LigasPrincipais = principais });

    [Fact]
    public void Conta_jogos_por_esporte_com_esporte_sem_jogo_zerado()
    {
        Jogo("f1", "soccer_epl", 2, "Arsenal", "Chelsea", "Premier League", "Inglaterra");
        Jogo("f2", "soccer_epl", 3, "Liverpool", "Everton", "Premier League", "Inglaterra");
        Jogo("b1", "basketball_nba", 4, "Lakers", "Celtics", "NBA", "EUA");

        var c = Catalogo().Contagens();

        c[Esportes.Futebol].Should().Be(2);
        c[Esportes.Basquete].Should().Be(1);
        c[Esportes.Tenis].Should().Be(0, "sem jogo: o menu mostra \"em breve\"");
        c[Esportes.FutebolAmericano].Should().Be(0);
    }

    [Fact]
    public void Ligas_populares_seguem_a_whitelist_e_sem_ela_as_de_mais_jogos()
    {
        Jogo("f1", "soccer_epl", 2, "Arsenal", "Chelsea", "Premier League", "Inglaterra");
        Jogo("f2", "soccer_brazil_campeonato", 3, "Flamengo", "Palmeiras", "Brasileirão", "Brasil");
        Jogo("f3", "soccer_spain_la_liga", 3, "Barcelona", "Girona", "La Liga", "Espanha");
        Jogo("b1", "basketball_nba", 4, "Lakers", "Celtics", "NBA", "EUA");
        Jogo("b2", "basketball_nba", 5, "Bulls", "Knicks", "NBA", "EUA");
        Jogo("b3", "basketball_euroleague", 5, "Real Madrid", "Olympiacos", "Euroleague", "Europa");

        var catalogo = Catalogo("soccer_brazil_campeonato", "soccer_epl");

        catalogo.LigasPopulares(Esportes.Futebol).Select(l => l.Id).Should().Equal("soccer_brazil_campeonato", "soccer_epl");
        catalogo.LigasPopulares(Esportes.Basquete).Select(l => l.Id).Should().Equal("basketball_nba", "basketball_euroleague");
        catalogo.Ligas(Esportes.Futebol).Select(l => l.Nome).Should().Equal("Brasileirão", "La Liga", "Premier League");
        catalogo.Ligas(Esportes.Basquete).Single(l => l.Id == "basketball_nba").Quantidade.Should().Be(2);
    }

    [Fact]
    public void Whitelist_padrao_poe_a_Ligue_1_em_5o_nas_populares_so_com_jogo_e_copa_fica_so_em_todas_as_ligas()
    {
        Jogo("epl", "soccer_epl", 2, "Arsenal", "Chelsea", "Premier League", "Inglaterra");
        Jogo("esp", "soccer_spain_la_liga", 3, "Barcelona", "Girona", "LaLiga", "Espanha");
        Jogo("ita", "soccer_italy_serie_a", 4, "Inter", "Milan", "Serie A", "Itália");
        Jogo("ger", "soccer_germany_bundesliga", 5, "Bayern", "Dortmund", "Bundesliga");
        Jogo("ucl", "soccer_uefa_champs_league", 6, "Real Madrid", "City", "Champions League");
        Jogo("cdf", "soccer_france_coupe_de_france", 1, "PSG", "Lens", "Coupe de France", "França");

        // Sem jogo da Ligue 1 na janela (pausa de inverno): ela nao aparece, como qualquer principal sem jogo.
        var semLigue1 = Catalogo().LigasPopulares(Esportes.Futebol).Select(l => l.Id).ToList();
        semLigue1.Should().Equal("soccer_epl", "soccer_spain_la_liga", "soccer_italy_serie_a", "soccer_germany_bundesliga",
            "soccer_uefa_champs_league");

        Jogo("fra", "soccer_france_ligue_one", 7, "Marseille", "Lyon", "Ligue 1", "França");
        var catalogo = Catalogo(); // sem config = VitrineOpcoes.LigasPadrao (producao)

        catalogo.LigasPopulares(Esportes.Futebol).Select(l => l.Id).Should().Equal(
            "soccer_epl", "soccer_spain_la_liga", "soccer_italy_serie_a", "soccer_germany_bundesliga", "soccer_france_ligue_one",
            "soccer_uefa_champs_league");
        catalogo.Ligas(Esportes.Futebol).Select(l => l.Id).Should().Contain(["soccer_france_ligue_one", "soccer_france_coupe_de_france"],
            "Todas as ligas tem as duas; a copa so ali");
    }

    [Fact]
    public void Destaque_pega_o_proximo_jogo_de_cada_liga_principal_primeiro_e_so_com_odd()
    {
        Jogo("epl1", "soccer_epl", 2, "Arsenal", "Chelsea", "Premier League");
        Jogo("epl2", "soccer_epl", 3, "Liverpool", "Everton", "Premier League");
        Jogo("bra1", "soccer_brazil_campeonato", 6, "Flamengo", "Palmeiras", "Brasileirão");
        Jogo("esp1", "soccer_spain_la_liga", 1, "Barcelona", "Girona", "La Liga");
        Jogo("semodd", "soccer_epl", 1, "Spurs", "Fulham", "Premier League", comOdd: false);
        Jogo("aovivo", "soccer_epl", -1, "Wolves", "Leeds", "Premier League", status: FixtureStatus.Live);

        var catalogo = Catalogo("soccer_brazil_campeonato", "soccer_epl");

        catalogo.Destaque(Esportes.Futebol, 2).Select(j => j.Value).Should().Equal("epl1", "bra1");
        catalogo.Destaque(Esportes.Futebol, 4).Select(j => j.Value).Should().Equal("esp1", "epl1", "epl2", "bra1");
        catalogo.Destaque(Esportes.Basquete).Should().BeEmpty();
        catalogo.AoVivo(Esportes.Futebol).Should().Be(1);
    }

    [Fact]
    public void Busca_por_time_jogo_ou_liga_sem_acento_e_com_todas_as_palavras()
    {
        Jogo("f1", "soccer_brazil_campeonato", 2, "São Paulo", "Grêmio", "Brasileirão", "Brasil");
        Jogo("f2", "soccer_brazil_campeonato", 5, "Flamengo", "São Paulo", "Brasileirão", "Brasil");
        Jogo("f3", "soccer_epl", 3, "Arsenal", "Chelsea", "Premier League", "Inglaterra");
        var catalogo = Catalogo();

        catalogo.Buscar("sao paulo").Select(r => r.Id).Should().Equal("f1", "f2");
        catalogo.Buscar("GREMIO").Single().Titulo.Should().Be("São Paulo x Grêmio");
        catalogo.Buscar("flamengo sao").Select(r => r.Id).Should().Equal("f2");
        var liga = catalogo.Buscar("brasileirao");
        liga[0].Should().Match<CatalogoVitrine.ResultadoBusca>(r => r.Tipo == "liga" && r.Id == "soccer_brazil_campeonato");
        liga.Skip(1).Should().OnlyContain(r => r.Tipo == "jogo");
        catalogo.Buscar("premier", limite: 1).Should().ContainSingle();
        catalogo.Buscar("a").Should().BeEmpty("menos de 2 letras");
        catalogo.Buscar("palmeiras").Should().BeEmpty();
    }

    [Fact]
    public void O_catalogo_se_refaz_so_no_ciclo_novo_do_book()
    {
        Jogo("f1", "soccer_epl", 2, "Arsenal", "Chelsea", "Premier League");
        var catalogo = Catalogo();
        catalogo.Buscar("everton").Should().BeEmpty();

        Jogo("f2", "soccer_epl", 3, "Liverpool", "Everton", "Premier League");

        catalogo.Buscar("everton").Should().ContainSingle();
        catalogo.Contagens()[Esportes.Futebol].Should().Be(2);
    }
}
