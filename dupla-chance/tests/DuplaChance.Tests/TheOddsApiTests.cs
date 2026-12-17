using System.Net;
using System.Text.Json;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.Escudos;
using DuplaChance.Ingestao.TheOddsApi;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Fonte real de odds (The Odds API v4): mapeamento DTO -> dominio, Dupla chance derivada, linha de
// gols, cota, chave fora dos erros e fallback. Nenhum teste chama a rede.
public sealed class TheOddsApiTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private const string Chave = "chave-secreta-de-teste";

    private const string Odds = """
    [
      {
        "id": "e1",
        "sport_key": "soccer_brazil_campeonato",
        "sport_title": "Brazil Série A",
        "commence_time": "2026-12-10T22:00:00Z",
        "home_team": "Flamengo",
        "away_team": "São Paulo",
        "bookmakers": [
          {
            "key": "pinnacle", "title": "Pinnacle", "last_update": "2026-12-09T11:58:20Z",
            "markets": [
              { "key": "h2h", "last_update": "2026-12-09T11:58:20Z", "outcomes": [
                { "name": "Flamengo", "price": 2.00 }, { "name": "São Paulo", "price": 4.00 }, { "name": "Draw", "price": 3.50 } ] },
              { "key": "totals", "last_update": "2026-12-09T11:58:20Z", "outcomes": [
                { "name": "Over", "price": 1.95, "point": 2.25 }, { "name": "Under", "price": 1.90, "point": 2.25 },
                { "name": "Over", "price": 2.20, "point": 3.0 }, { "name": "Under", "price": 1.70, "point": 3.0 } ] }
            ]
          },
          {
            "key": "betfair_ex_eu", "title": "Betfair", "last_update": "2026-12-09T11:50:00Z",
            "markets": [
              { "key": "h2h", "outcomes": [
                { "name": "Flamengo", "price": 2.10 }, { "name": "São Paulo", "price": 3.90 }, { "name": "Draw", "price": 3.40 } ] },
              { "key": "totals", "outcomes": [
                { "name": "Over", "price": 1.80, "point": 2.5 }, { "name": "Under", "price": 2.05, "point": 2.5 } ] }
            ]
          }
        ]
      },
      {
        "id": "e2",
        "sport_key": "soccer_brazil_campeonato",
        "commence_time": "2026-12-11T00:30:00Z",
        "home_team": "Palmeiras",
        "away_team": "Grêmio",
        "bookmakers": [
          { "key": "betfair_ex_eu", "title": "Betfair", "markets": [
              { "key": "h2h", "outcomes": [ { "name": "Palmeiras", "price": 1.80 }, { "name": "Draw", "price": 3.60 } ] }
          ] }
        ]
      },
      { "id": "e3", "commence_time": "2026-12-12T20:00:00Z", "home_team": "Bahia", "away_team": "Vasco", "bookmakers": [] }
    ]
    """;

    private static List<OaEvento> Eventos() => JsonSerializer.Deserialize<List<OaEvento>>(Odds, Json)!;

    private static LoteTheOddsApi Lote(string? casa = null)
        => TheOddsApiMapeador.MontarLote(Eventos(), "soccer_brazil_campeonato", casa, Agora);

    private static decimal Odd(LoteOdds lote, string selecao) => lote.Precos.Single(p => p.SelectionId.Value == selecao).Odd;

    // ---------- mapeamento ----------

    [Fact]
    public void Evento_vira_Fixture_com_inicio_e_escudos_e_sem_metadados_que_o_provedor_nao_traz()
    {
        var jogo = Lote().Lote.Jogos[0];

        jogo.Id.Value.Should().Be("oa-e1");
        jogo.CompetitionId.Should().Be("the-odds-api:soccer_brazil_campeonato");
        jogo.Mandante.Should().Be("Flamengo");
        jogo.Visitante.Should().Be("São Paulo");
        jogo.Inicio.Should().Be(new DateTimeOffset(2026, 12, 10, 22, 0, 0, TimeSpan.Zero));
        jogo.Status.Should().Be(FixtureStatus.Scheduled);
        jogo.MandanteLogoUrl.Should().Be("/api/escudos/flamengo");
        jogo.VisitanteLogoUrl.Should().Be("/api/escudos/sao-paulo");
        // O Brasileirao agora esta no mapa (24 competicoes): liga, pais e badge vem dele.
        jogo.Liga.Should().Be("Brasileirão Série A");
        jogo.Pais.Should().Be("Brasil");
        jogo.LigaLogoUrl.Should().Be("/api/escudos/liga/brasileirao-serie-a");
        jogo.Rodada.Should().BeNull();
        jogo.Estadio.Should().BeNull();
        jogo.Arbitro.Should().BeNull();
    }

    [Theory]
    [InlineData("soccer_epl", "Premier League", "Inglaterra", "/api/escudos/liga/premier-league")]
    [InlineData("soccer_spain_la_liga", "LaLiga", "Espanha", "/api/escudos/liga/laliga")]
    [InlineData("soccer_italy_serie_a", "Serie A", "Itália", "/api/escudos/liga/serie-a-italia")]
    [InlineData("soccer_uefa_champs_league", "Champions League", null, "/api/escudos/liga/champions-league")]
    [InlineData("soccer_uefa_europa_league", "Liga Europa", null, "/api/escudos/liga/liga-europa")]
    [InlineData("soccer_france_ligue_one", "Ligue 1", "França", "/api/escudos/liga/ligue-1")]
    [InlineData("soccer_brazil_campeonato", "Brasileirão Série A", "Brasil", "/api/escudos/liga/brasileirao-serie-a")]
    [InlineData("soccer_brazil_copa_brasil", "Copa do Brasil", "Brasil", "/api/escudos/liga/copa-do-brasil")]
    [InlineData("soccer_efl_champ", "Championship", "Inglaterra", "/api/escudos/liga/championship")]
    [InlineData("soccer_germany_bundesliga", "Bundesliga", null, "/api/escudos/liga/bundesliga")]
    [InlineData("soccer_conmebol_copa_libertadores", "Copa Libertadores", null, "/api/escudos/liga/copa-libertadores")]
    [InlineData("basketball_nba", "NBA", null, "/api/escudos/liga/nba")]
    [InlineData("americanfootball_nfl", "NFL", null, "/api/escudos/liga/nfl")]
    public void Sport_do_mapa_preenche_liga_pais_e_badge(string sport, string liga, string? pais, string logo)
    {
        var evento = Eventos()[0] with { SportKey = sport };

        var jogo = TheOddsApiMapeador.MapearJogo(evento, sport);

        jogo.Liga.Should().Be(liga);
        jogo.Pais.Should().Be(pais);
        jogo.LigaLogoUrl.Should().Be(logo);
    }

    [Fact]
    public void Sport_fora_do_mapa_fica_sem_liga()
    {
        var jogo = TheOddsApiMapeador.MapearJogo(Eventos()[0] with { SportKey = "soccer_japan_j_league" }, "x");

        jogo.Liga.Should().BeNull();
        jogo.Pais.Should().BeNull();
        jogo.LigaLogoUrl.Should().BeNull();
    }

    /// <summary>Copas sem idLeague conferido no TheSportsDB: o badge e procurado pelo nome (fallback: monograma).</summary>
    internal static readonly HashSet<string> SemIdTheSportsDb = ["soccer_italy_supercoppa", "soccer_portugal_taca_de_portugal"];

    [Fact]
    public void Mapa_de_ligas_tem_slugs_validos_e_unicos()
    {
        LigasTheOddsApi.Todas.Should().HaveCount(33); // 24 + 9 copas/supercopas
        LigasTheOddsApi.Todas.Select(l => l.SportKey).Should().OnlyHaveUniqueItems();
        LigasTheOddsApi.Todas.Select(l => l.Slug).Should().OnlyHaveUniqueItems().And.OnlyContain(s => SlugEscudo.Valida(s));
        LigasTheOddsApi.Todas.Where(l => !SemIdTheSportsDb.Contains(l.SportKey)).Should().OnlyContain(l => l.IdTheSportsDb != null);
    }

    [Fact]
    public void Sem_BookmakerKey_usa_a_primeira_casa_e_produz_1x2_dupla_chance_e_total_de_gols()
    {
        var (lote, derivados) = Lote();

        lote.Mercados.Where(m => m.FixtureId.Value == "oa-e1").Select(m => m.Id.Value).Should().Equal(
            "oa-e1:1x2", "oa-e1:dupla_chance", "oa-e1:total_gols_2.25", "oa-e1:total_gols_3.0");
        lote.Mercados.Should().NotContain(m => m.Tipo == "ambas_marcam");

        Odd(lote, "oa-e1:1x2:casa").Should().Be(2.00m);
        Odd(lote, "oa-e1:1x2:empate").Should().Be(3.50m);
        Odd(lote, "oa-e1:1x2:fora").Should().Be(4.00m);
        lote.Selecoes.Single(s => s.Id.Value == "oa-e1:1x2:fora").Rotulo.Should().Be("São Paulo");

        derivados.Select(d => d.Value).Should().Equal("oa-e1:dupla_chance");

        // Versao = last_update do mercado em segundos Unix.
        var preco = lote.Precos.Single(p => p.SelectionId.Value == "oa-e1:1x2:casa");
        preco.AsOf.Should().Be(new DateTimeOffset(2026, 12, 9, 11, 58, 20, TimeSpan.Zero));
        preco.Version.Should().Be(preco.AsOf.ToUnixTimeSeconds());
    }

    [Fact]
    public void Dupla_chance_e_derivada_pelas_probabilidades_do_h2h_da_mesma_casa()
    {
        var lote = Lote().Lote;

        // p1 = 0.5, pX = 0.285714, p2 = 0.25
        Odd(lote, "oa-e1:dupla_chance:1x").Should().Be(1.27m); // 1/0.785714 = 1.2727
        Odd(lote, "oa-e1:dupla_chance:12").Should().Be(1.33m); // 1/0.75     = 1.3333
        Odd(lote, "oa-e1:dupla_chance:x2").Should().Be(1.87m); // 1/0.535714 = 1.8667
        lote.Selecoes.Single(s => s.Id.Value == "oa-e1:dupla_chance:x2").Rotulo.Should().Be("Empate ou São Paulo");
    }

    [Fact]
    public void Total_de_gols_usa_a_linha_mais_proxima_de_2_5()
    {
        var lote = Lote().Lote;

        // 2.25 (distancia 0.25) vence 3.0 (0.5).
        Odd(lote, "oa-e1:total_gols_2.25:mais").Should().Be(1.95m);
        Odd(lote, "oa-e1:total_gols_2.25:menos").Should().Be(1.90m);
        lote.Selecoes.Single(s => s.Id.Value == "oa-e1:total_gols_2.25:mais").Rotulo.Should().Be("Mais de 2.25");
    }

    // ---------- varias linhas de Total de gols ----------

    private static OaMercado Totais(params (decimal Linha, decimal? Mais, decimal? Menos)[] linhas)
        => new(TheOddsApiMapeador.MercadoTotals, null, linhas
            .SelectMany(l => new[]
            {
                l.Mais is { } o ? new OaOutcome("Over", o, l.Linha) : null,
                l.Menos is { } u ? new OaOutcome("Under", u, l.Linha) : null,
            })
            .OfType<OaOutcome>()
            .ToList());

    private static readonly OaMercado TotaisCompletos = Totais(
        (3.5m, 3.10m, 1.36m), (0.5m, 1.06m, 9.00m), (2.5m, 1.90m, 1.90m),
        (1.5m, 1.30m, 3.40m), (4.5m, 5.50m, 1.14m), (2.75m, 2.05m, 1.78m));

    [Fact]
    public void Pega_as_N_linhas_mais_proximas_de_2_5_em_ordem_crescente()
    {
        TheOddsApiMapeador.LinhasMaisProximas(TotaisCompletos, 3).Select(l => l.Linha)
            .Should().Equal(1.5m, 2.5m, 2.75m); // 2.5 (0), 2.75 (0.25); 1.5 e 3.5 empatam em 1: vai a menor
    }

    [Fact]
    public void Empate_de_distancia_prefere_a_linha_menor()
    {
        var sem275 = Totais((3.5m, 3.10m, 1.36m), (2.5m, 1.90m, 1.90m), (1.5m, 1.30m, 3.40m), (4.5m, 5.50m, 1.14m));

        TheOddsApiMapeador.LinhasMaisProximas(sem275, 2).Select(l => l.Linha).Should().Equal(1.5m, 2.5m);
        TheOddsApiMapeador.LinhasMaisProximas(sem275, 3).Select(l => l.Linha).Should().Equal(1.5m, 2.5m, 3.5m);
    }

    [Fact]
    public void Linha_sem_Over_ou_Under_valido_e_pulada_e_a_proxima_entra_no_lugar()
    {
        var totais = Totais((2.5m, 1.90m, null), (1.5m, 1.30m, 3.40m), (3.5m, 1.00m, 1.36m), (0.5m, 1.06m, 9.00m), (4.5m, 5.50m, 1.14m));

        // 2.5 sem Under e 3.5 com Over invalido (1.00) ficam fora; entram 1.5, 0.5 e 4.5.
        TheOddsApiMapeador.LinhasMaisProximas(totais, 3).Select(l => l.Linha).Should().Equal(0.5m, 1.5m, 4.5m);
    }

    [Theory]
    [InlineData(1, new[] { "2.5" })]
    [InlineData(0, new[] { "2.5" })]
    [InlineData(10, new[] { "0.5", "1.5", "2.5", "2.75", "3.5", "4.5" })]
    public void Quantidade_de_linhas_e_configuravel(int quantidade, string[] esperadas)
    {
        TheOddsApiMapeador.LinhasMaisProximas(TotaisCompletos, quantidade)
            .Select(l => l.Linha.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Should().Equal(esperadas);
    }

    [Fact]
    public void Cada_linha_vira_um_mercado_total_gols_depois_do_1x2_e_da_dupla_chance()
    {
        var evento = Eventos()[0] with
        {
            Bookmakers = [new OaBookmaker("pinnacle", "Pinnacle", null,
            [
                new OaMercado("h2h", null, [new("Flamengo", 2.00m, null), new("Draw", 3.50m, null), new("São Paulo", 4.00m, null)]),
                TotaisCompletos,
            ])],
        };

        var (lote, derivados) = TheOddsApiMapeador.MontarLote([evento], "soccer_epl", null, Agora, linhasTotais: 3);

        lote.Mercados.Select(m => m.Id.Value).Should().Equal(
            "oa-e1:1x2", "oa-e1:dupla_chance", "oa-e1:total_gols_1.5", "oa-e1:total_gols_2.5", "oa-e1:total_gols_2.75");
        lote.Mercados.Single(m => m.Id.Value == "oa-e1:total_gols_1.5").Should().Match<Market>(m =>
            m.Tipo == "total_gols_1.5" && m.Nome == "Total de gols 1.5");
        Odd(lote, "oa-e1:total_gols_2.5:mais").Should().Be(1.90m);
        Odd(lote, "oa-e1:total_gols_1.5:menos").Should().Be(3.40m);
        lote.Selecoes.Single(x => x.Id.Value == "oa-e1:total_gols_2.75:menos").Rotulo.Should().Be("Menos de 2.75");
        lote.Mercados.Should().NotContain(m => m.Tipo == "ambas_marcam" || m.Tipo.Contains("handicap"));
        derivados.Select(d => d.Value).Should().Equal("oa-e1:dupla_chance");
    }

    [Fact]
    public async Task Feed_usa_TheOddsApi_LinhasTotais()
    {
        var http = new ApiFalsa();
        var lote = await Fonte(http, o => o.LinhasTotais = 1).BuscarAsync();

        lote.Mercados.Where(m => m.Tipo.StartsWith("total_gols_")).Select(m => m.Id.Value)
            .Should().Equal("oa-e1:total_gols_2.25");
        new TheOddsApiOpcoes().LinhasTotais.Should().Be(3);
    }

    [Fact]
    public void BookmakerKey_configurada_escolhe_a_casa()
    {
        var lote = Lote("betfair_ex_eu").Lote;

        Odd(lote, "oa-e1:1x2:casa").Should().Be(2.10m);
        lote.Mercados.Should().Contain(m => m.Id.Value == "oa-e1:total_gols_2.5");
        Odd(lote, "oa-e1:total_gols_2.5:mais").Should().Be(1.80m);
    }

    [Fact]
    public void Casa_configurada_ausente_no_evento_tira_o_evento()
    {
        Lote("bet365").Lote.Jogos.Should().BeEmpty();
    }

    [Fact]
    public void H2h_incompleto_e_evento_sem_casas_ficam_de_fora()
    {
        var lote = Lote("betfair_ex_eu").Lote;

        // e2: h2h sem o preco do visitante -> sem 1x2 nem dupla chance -> sem mercado -> fora da vitrine.
        lote.Jogos.Select(j => j.Id.Value).Should().Equal("oa-e1");
        lote.Mercados.Should().NotContain(m => m.FixtureId.Value == "oa-e2" || m.FixtureId.Value == "oa-e3");
    }

    [Theory]
    [InlineData(1.01, 15.0, 30.0)]
    [InlineData(1.05, 1.05, 1.05)]
    public void Dupla_chance_nunca_fica_abaixo_de_1_01(double o1, double oX, double o2)
    {
        var (a, b, c) = TheOddsApiMapeador.DuplaChance((decimal)o1, (decimal)oX, (decimal)o2);
        new[] { a, b, c }.Should().OnlyContain(x => x >= 1.01m);
    }

    // ---------- cliente ----------

    [Fact]
    public async Task Cliente_manda_so_GET_com_a_chave_e_os_parametros_na_query_e_le_a_cota()
    {
        var http = new ApiFalsa();
        var cliente = Cliente(http);

        var eventos = await cliente.OddsAsync("soccer_brazil_campeonato");

        eventos.Should().HaveCount(3);
        var p = http.Pedidos.Single();
        p.Rota.Should().Be("/v4/sports/soccer_brazil_campeonato/odds/");
        p.Query.Should().Contain($"apiKey={Chave}").And.Contain("regions=eu").And.Contain("markets=h2h%2Ctotals")
            .And.Contain("oddsFormat=decimal").And.Contain("dateFormat=iso");
        cliente.CotaRestante.Should().Be(480);
        cliente.CotaAtual!.Usadas.Should().Be(20);
        cliente.CotaAtual.UltimaChamada.Should().Be(2);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{\"message\":\"API key is not valid\"}")]
    [InlineData(HttpStatusCode.TooManyRequests, "{}")]
    [InlineData(HttpStatusCode.OK, "isto nao e json")]
    public async Task Erro_HTTP_ou_JSON_vira_excecao_sem_a_chave_na_mensagem(HttpStatusCode status, string corpo)
    {
        var http = new ApiFalsa();
        http.Responder(_ => corpo, status);

        var ex = await Cliente(http).Invoking(c => c.OddsAsync("soccer_brazil_campeonato"))
            .Should().ThrowAsync<TheOddsApiException>();

        ex.Which.Message.Should().Contain("/sports/soccer_brazil_campeonato/odds/").And.NotContain(Chave).And.NotContain("apiKey");
    }

    [Fact]
    public async Task Scores_esta_preparado_no_cliente()
    {
        var http = new ApiFalsa();
        http.Responder(_ => """[{"id":"e1","commence_time":"2026-12-08T22:00:00Z","completed":true,"home_team":"Flamengo","away_team":"São Paulo","scores":[{"name":"Flamengo","score":"2"},{"name":"São Paulo","score":"1"}]}]""");

        var placares = await Cliente(http).PlacaresAsync("soccer_brazil_campeonato");

        placares.Single().Completed.Should().BeTrue();
        http.Pedidos.Single().Rota.Should().Be("/v4/sports/soccer_brazil_campeonato/scores/");
        http.Pedidos.Single().Query.Should().Contain("daysFrom=1");
    }

    // ---------- feed source ----------

    [Fact]
    public async Task Feed_percorre_os_sports_pulando_vazios_e_concatena()
    {
        var http = new ApiFalsa();
        http.Responder(rota => rota.Contains("soccer_epl") ? "[]" : Odds);
        var fonte = Fonte(http, o => o.Sports = ["soccer_brazil_campeonato", " ", "soccer_epl"]);

        var lote = await fonte.BuscarAsync();

        http.Pedidos.Select(p => p.Rota).Should().Equal(
            "/v4/sports/soccer_brazil_campeonato/odds/", "/v4/sports/soccer_epl/odds/");
        lote.Jogos.Select(j => j.Id.Value).Should().Equal("oa-e1"); // e2 (h2h incompleto) e e3 (sem casas) ficam fora
        lote.Precos.Select(p => p.SelectionId).Should().OnlyHaveUniqueItems();
    }

    // ---------- tenis ATP: torneios descobertos em /sports ----------

    private const string SportsTenis = """
        [
          {"key":"tennis_atp_aus_open_singles","group":"Tennis","title":"ATP Australian Open","active":true,"has_outrights":false},
          {"key":"tennis_wta_aus_open_singles","group":"Tennis","title":"WTA Australian Open","active":true,"has_outrights":false},
          {"key":"tennis_atp_wimbledon","group":"Tennis","title":"ATP Wimbledon","active":false,"has_outrights":false},
          {"key":"soccer_epl","group":"Soccer","title":"EPL","active":true,"has_outrights":false}
        ]
        """;

    [Fact]
    public async Task Tenis_habilitado_consulta_sports_e_busca_so_os_torneios_ATP_ativos()
    {
        var http = new ApiFalsa();
        http.Responder(rota => rota == "/v4/sports/" ? SportsTenis : rota.Contains("tennis") ? "[]" : Odds);

        await Fonte(http, tenis: true).BuscarAsync();

        http.Pedidos.Select(p => p.Rota).Should().Equal(
            "/v4/sports/", "/v4/sports/soccer_brazil_campeonato/odds/", "/v4/sports/tennis_atp_aus_open_singles/odds/");
        http.Pedidos[0].Query.Should().Contain("all=true");
    }

    [Fact]
    public async Task Tenis_habilitado_sem_torneio_ativo_segue_so_com_os_configurados()
    {
        var http = new ApiFalsa();
        http.Responder(rota => rota == "/v4/sports/" ? "[]" : Odds); // entressafra (dezembro)

        var lote = await Fonte(http, tenis: true).BuscarAsync();

        http.Pedidos.Select(p => p.Rota).Should().Equal("/v4/sports/", "/v4/sports/soccer_brazil_campeonato/odds/");
        lote.Jogos.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Tenis_desligado_nao_consulta_sports()
    {
        var http = new ApiFalsa();

        await Fonte(http).BuscarAsync();

        http.Pedidos.Select(p => p.Rota).Should().Equal("/v4/sports/soccer_brazil_campeonato/odds/");
    }

    [Fact]
    public void Sports_nao_configurado_usa_o_padrao()
    {
        new TheOddsApiOpcoes().SportsAtivos().Should().Equal("soccer_brazil_campeonato");
        new TheOddsApiOpcoes { Sports = ["soccer_epl", "SOCCER_EPL", ""] }.SportsAtivos().Should().Equal("soccer_epl");
    }

    [Fact]
    public async Task Sem_chave_cai_no_simulado_sem_chamar_a_API()
    {
        var http = new ApiFalsa();
        var composta = new FonteOddsComFallback(
            Fonte(http, o => o.ApiKey = ""), new FeedSimulado(new RelogioFixo(Agora)), true,
            NullLogger<FonteOddsComFallback>.Instance);

        var lote = await composta.BuscarAsync();

        http.Pedidos.Should().BeEmpty();
        composta.Nome.Should().Be("simulado");
        lote.Jogos.Should().NotBeEmpty();
    }

    // ---------- registro (Feed:Fonte) ----------

    [Fact]
    public void Feed_Fonte_theoddsapi_registra_a_fonte_com_fallback_e_o_cliente()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Feed:Fonte"] = "TheOddsApi" })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        new IngestaoModule().RegistrarServicos(services, config);
        var sp = services.BuildServiceProvider();

        sp.GetRequiredService<IOddsFeedSource>().Should().BeOfType<FonteOddsComFallback>()
            .Which.Nome.Should().Be("the-odds-api");
        sp.GetRequiredService<TheOddsApiClient>().TemChave.Should().BeFalse();
    }

    // ---------- apoio ----------

    private static TheOddsApiOpcoes Opcoes(Action<TheOddsApiOpcoes>? ajuste = null)
    {
        var o = new TheOddsApiOpcoes { ApiKey = Chave };
        ajuste?.Invoke(o);
        return o;
    }

    private static TheOddsApiClient Cliente(ApiFalsa http, Action<TheOddsApiOpcoes>? ajuste = null)
        => new(http, Options.Create(Opcoes(ajuste)), new RelogioFixo(Agora));

    private static TheOddsApiFeedSource Fonte(ApiFalsa http, Action<TheOddsApiOpcoes>? ajuste = null, bool tenis = false)
    {
        var opcoes = Options.Create(Opcoes(ajuste));
        var relogio = new RelogioFixo(Agora);
        return new TheOddsApiFeedSource(new TheOddsApiClient(http, opcoes, relogio), opcoes, relogio,
            NullLogger<TheOddsApiFeedSource>.Instance, Options.Create(new FeedTenisOpcoes { Habilitado = tenis }));
    }

    /// <summary>The Odds API falsa: so GET no host oficial; grava rota e query; manda os headers de cota.</summary>
    private sealed class ApiFalsa : HttpMessageHandler, IHttpClientFactory
    {
        public sealed record Pedido(string Rota, string Query);

        private Func<string, string> _corpo = _ => Odds;
        private HttpStatusCode _status = HttpStatusCode.OK;
        public List<Pedido> Pedidos { get; } = new();

        public void Responder(Func<string, string> corpo, HttpStatusCode status = HttpStatusCode.OK)
            => (_corpo, _status) = (corpo, status);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            uri.Host.Should().Be("api.the-odds-api.com");
            request.Method.Should().Be(HttpMethod.Get);
            Pedidos.Add(new Pedido(uri.AbsolutePath, uri.Query));

            var resposta = new HttpResponseMessage(_status) { Content = new StringContent(_corpo(uri.AbsolutePath)) };
            resposta.Headers.Add("x-requests-remaining", "480");
            resposta.Headers.Add("x-requests-used", "20");
            resposta.Headers.Add("x-requests-last", "2");
            return Task.FromResult(resposta);
        }
    }
}
