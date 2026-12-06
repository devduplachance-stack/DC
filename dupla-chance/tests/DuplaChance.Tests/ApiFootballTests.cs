using System.Net;
using System.Text.Json;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.ApiFootball;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Fonte real de odds (API-Football v3): mapeamento DTO -> dominio, logos, arbitro, cota e fallback.
// Nenhum teste chama a rede: o HttpClient roda sobre um handler falso com as amostras da v3.
public sealed class ApiFootballTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static List<T> Resposta<T>(string json)
        => JsonSerializer.Deserialize<AfEnvelope<List<T>>>(json, Json)!.Response!;

    private static LoteOdds LoteDasAmostras(IdsApostas? ids = null)
        => ApiFootballMapeador.MontarLote(
            Resposta<AfFixtureItem>(ApiFootballAmostras.Fixtures),
            Resposta<AfOddsItem>(ApiFootballAmostras.Odds),
            [], bookmakerId: 8, ids ?? IdsApostas.Padrao, Agora);

    private static decimal Odd(LoteOdds lote, string selecao) => lote.Precos.Single(p => p.SelectionId.Value == selecao).Odd;

    // ---------- mapeamento ----------

    [Fact]
    public void Fixture_da_v3_vira_Fixture_com_os_metadados()
    {
        var jogo = ApiFootballMapeador.MapearJogo(Resposta<AfFixtureItem>(ApiFootballAmostras.Fixtures)[0]);

        jogo.Id.Value.Should().Be("af-1180501");
        jogo.CompetitionId.Should().Be("api-football:71");
        jogo.Mandante.Should().Be("Flamengo");
        jogo.Visitante.Should().Be("Palmeiras");
        jogo.Inicio.Should().Be(new DateTimeOffset(2026, 12, 6, 19, 0, 0, TimeSpan.Zero)); // 16:00 -03:00
        jogo.Status.Should().Be(FixtureStatus.Scheduled);
        jogo.Liga.Should().Be("Brasileirão Série A");
        jogo.Pais.Should().Be("Brasil");
        jogo.Rodada.Should().Be("Rodada 37");
        jogo.Estadio.Should().Be("Estádio do Maracanã");
        jogo.Cidade.Should().Be("Rio de Janeiro, Rio de Janeiro");
        jogo.Arbitro.Should().Be("Wilton Pereira Sampaio");
        jogo.ArbitroPais.Should().Be("Brasil");
        // Escudo pela propria API (slug do nome), nunca hotlink ao CDN do provedor.
        jogo.LigaLogoUrl.Should().BeNull();
        jogo.MandanteLogoUrl.Should().Be("/api/escudos/flamengo");
        jogo.VisitanteLogoUrl.Should().Be("/api/escudos/palmeiras");
    }

    [Fact]
    public void Campos_ausentes_viram_null()
    {
        var jogo = ApiFootballMapeador.MapearJogo(Resposta<AfFixtureItem>(ApiFootballAmostras.Fixtures)[1]);

        jogo.Arbitro.Should().BeNull();
        jogo.ArbitroPais.Should().BeNull();
        jogo.Estadio.Should().BeNull();
        jogo.Cidade.Should().BeNull();
    }

    [Fact]
    public void Odds_da_v3_viram_os_quatro_mercados_com_os_ids_do_feed_simulado()
    {
        var lote = LoteDasAmostras();

        lote.Mercados.Where(m => m.FixtureId.Value == "af-1180501").Select(m => m.Id.Value).Should().Equal(
            "af-1180501:1x2", "af-1180501:dupla_chance", "af-1180501:ambas_marcam", "af-1180501:total_gols_2.5");

        Odd(lote, "af-1180501:1x2:casa").Should().Be(2.10m);
        Odd(lote, "af-1180501:1x2:empate").Should().Be(3.25m);
        Odd(lote, "af-1180501:1x2:fora").Should().Be(3.60m);
        Odd(lote, "af-1180501:dupla_chance:1x").Should().Be(1.28m);
        Odd(lote, "af-1180501:dupla_chance:12").Should().Be(1.33m);
        Odd(lote, "af-1180501:dupla_chance:x2").Should().Be(1.70m);
        Odd(lote, "af-1180501:ambas_marcam:sim").Should().Be(1.85m);
        Odd(lote, "af-1180501:ambas_marcam:nao").Should().Be(1.95m);
        // Linha 2.5 do jogo inteiro (id 5), nao a do primeiro tempo (id 6) nem as outras linhas.
        Odd(lote, "af-1180501:total_gols_2.5:mais").Should().Be(2.05m);
        Odd(lote, "af-1180501:total_gols_2.5:menos").Should().Be(1.75m);

        lote.Selecoes.Single(s => s.Id.Value == "af-1180501:1x2:casa").Rotulo.Should().Be("Flamengo");
        lote.Selecoes.Single(s => s.Id.Value == "af-1180501:dupla_chance:12").Rotulo.Should().Be("Flamengo ou Palmeiras");
        lote.Selecoes.Single(s => s.Id.Value == "af-1180501:total_gols_2.5:mais").Rotulo.Should().Be("Mais de 2.5");
    }

    [Fact]
    public void Preco_carrega_a_versao_e_o_instante_do_update_do_feed()
    {
        var preco = LoteDasAmostras().Precos.Single(p => p.SelectionId.Value == "af-1180501:1x2:casa");
        var update = new DateTimeOffset(2026, 12, 5, 9, 49, 31, TimeSpan.Zero);

        preco.AsOf.Should().Be(update);
        preco.Version.Should().Be(update.ToUnixTimeSeconds());
        preco.Estado.Should().Be(PriceState.Open);
    }

    [Fact]
    public void So_a_casa_escolhida_mercado_incompleto_fica_fora_e_jogo_sem_fixture_e_ignorado()
    {
        var lote = LoteDasAmostras();

        // Bwin (9.99) ignorada.
        lote.Precos.Should().NotContain(p => p.Odd == 9.99m);
        // 1180502: 1x2 sem "Away" fica fora; ambas marcam entra.
        lote.Mercados.Where(m => m.FixtureId.Value == "af-1180502").Select(m => m.Tipo).Should().Equal("ambas_marcam");
        // 999 tem odds mas nao veio no /fixtures.
        lote.Jogos.Select(j => j.Id.Value).Should().Equal("af-1180501", "af-1180502");
    }

    [Fact]
    public void Jogo_sem_odds_da_casa_nao_entra_na_vitrine()
    {
        var lote = ApiFootballMapeador.MontarLote(
            Resposta<AfFixtureItem>(ApiFootballAmostras.Fixtures), [], [], 8, IdsApostas.Padrao, Agora);

        lote.Jogos.Should().BeEmpty();
        lote.Mercados.Should().BeEmpty();
    }

    [Fact]
    public void Aposta_casa_pelo_nome_mesmo_se_o_id_mudar()
    {
        // Ids "errados" (como se a API tivesse renumerado): o nome ainda acha as quatro.
        var lote = LoteDasAmostras(new IdsApostas(ResultadoFinal: 101, DuplaChance: 112, AmbasMarcam: 108, TotalGols: 105));

        lote.Mercados.Count(m => m.FixtureId.Value == "af-1180501").Should().Be(4);
        Odd(lote, "af-1180501:total_gols_2.5:mais").Should().Be(2.05m);
    }

    [Fact]
    public void Ids_de_aposta_sao_confirmados_pelo_nome_no_catalogo()
    {
        IdsApostas.DoCatalogo(Resposta<AfIdNome>(ApiFootballAmostras.Bets)).Should().Be(IdsApostas.Padrao);
        IdsApostas.DoCatalogo([new AfIdNome(77, "Match Winner")]).Should().Be(IdsApostas.Padrao with { ResultadoFinal = 77 });
    }

    [Theory]
    [InlineData("Wilton Pereira Sampaio, Brazil", "Wilton Pereira Sampaio", "Brasil")]
    [InlineData("Anthony Taylor, England", "Anthony Taylor", "Inglaterra")]
    [InlineData("M. Oliver,England", "M. Oliver", "Inglaterra")]
    [InlineData("Felix Zwayer, Germany", "Felix Zwayer", "Alemanha")]
    [InlineData("Ramon Abatti Abel, Mongolia", "Ramon Abatti Abel", "Mongolia")]
    [InlineData("Raphael Claus", "Raphael Claus", null)]
    [InlineData("  ", null, null)]
    [InlineData(null, null, null)]
    public void Arbitro_separa_nome_e_pais_na_virgula(string? referee, string? nome, string? pais)
    {
        ApiFootballMapeador.SepararArbitro(referee).Should().Be((nome, pais));
    }

    [Fact]
    public void Escudo_do_time_sem_acento_no_feed_cai_na_mesma_chave()
    {
        // A v3 manda "Sao Paulo"; o feed simulado, "São Paulo": mesma chave de cache.
        ApiFootballMapeador.MapearJogo(Resposta<AfFixtureItem>(ApiFootballAmostras.Fixtures)[1])
            .MandanteLogoUrl.Should().Be("/api/escudos/sao-paulo");
    }

    [Theory]
    [InlineData("NS", FixtureStatus.Scheduled)]
    [InlineData("TBD", FixtureStatus.Scheduled)]
    [InlineData("1H", FixtureStatus.Live)]
    [InlineData("HT", FixtureStatus.Live)]
    [InlineData("FT", FixtureStatus.Finished)]
    [InlineData("PEN", FixtureStatus.Finished)]
    [InlineData("PST", FixtureStatus.Postponed)]
    [InlineData("CANC", FixtureStatus.Abandoned)]
    [InlineData("SUSP", FixtureStatus.Suspended)]
    [InlineData("XYZ", FixtureStatus.Suspended)]
    [InlineData(null, FixtureStatus.Suspended)]
    public void Status_curto_vira_FixtureStatus_e_o_desconhecido_fecha(string? curto, FixtureStatus esperado)
    {
        ApiFootballMapeador.MapearStatus(curto).Should().Be(esperado);
    }

    [Theory]
    [InlineData("Regular Season - 37", "Rodada 37")]
    [InlineData("Round of 16", "Round of 16")]
    public void Rodada_regular_vira_Rodada_N(string round, string esperado)
    {
        ApiFootballMapeador.NomeRodada(round).Should().Be(esperado);
    }

    // ---------- fonte (client + mapeador) sobre HTTP falso ----------

    [Fact]
    public async Task Fonte_busca_com_a_chave_no_header_e_le_a_cota_dos_headers()
    {
        var http = ApiFalsa.Completa();
        var (fonte, cliente) = Fonte(http);

        var lote = await fonte.BuscarAsync();

        lote.Jogos.Should().HaveCount(2);
        lote.Mercados.Should().HaveCount(5);
        http.Pedidos.Should().OnlyContain(p => p.Chave == "chave-de-teste");
        http.Pedidos.Select(p => p.Rota).Should().Equal("/status", "/odds/bets", "/fixtures", "/odds");
        http.Pedidos.Single(p => p.Rota == "/odds").Query.Should().Contain("league=71").And.Contain("season=2026").And.Contain("bookmaker=8");
        http.Pedidos.Single(p => p.Rota == "/fixtures").Query.Should().Contain("next=10").And.Contain("timezone=America%2FSao_Paulo");
        cliente.CotaAtual.Should().BeEquivalentTo(new { RestanteDia = 87, LimiteDia = 100, RestanteMinuto = 9, LimiteMinuto = 10 });

        // Catalogo de apostas: 1 vez por processo.
        await fonte.BuscarAsync();
        http.Pedidos.Count(p => p.Rota == "/odds/bets").Should().Be(1);
    }

    [Fact]
    public async Task Sem_BookmakerId_escolhe_uma_casa_preferida_de_odds_bookmakers_uma_vez()
    {
        var http = ApiFalsa.Completa();
        var (fonte, _) = Fonte(http, o => o.BookmakerId = null);

        await fonte.BuscarAsync();
        await fonte.BuscarAsync();

        http.Pedidos.Count(p => p.Rota == "/odds/bookmakers").Should().Be(1);
        http.Pedidos.Where(p => p.Rota == "/odds").Should().OnlyContain(p => p.Query.Contains("bookmaker=8")); // Bet365
    }

    [Fact]
    public async Task Jogo_que_saiu_do_next_e_buscado_por_id_fecha_no_book_e_guarda_o_placar()
    {
        var http = ApiFalsa.Completa();
        var (fonte, _) = Fonte(http);
        var book = new PriceBook(new RelogioFixo(Agora));
        book.Atualizar(await fonte.BuscarAsync(), Agora);
        book.MercadoAberto(new MarketId("af-1180501:1x2")).Should().BeTrue();

        // Proxima atualizacao: o jogo ja acabou e saiu do "next".
        http.Responder("/fixtures", q => q.Contains("ids=1180501") ? ApiFootballAmostras.FixtureEncerrado : ApiFootballAmostras.Vazio);
        book.Atualizar(await fonte.BuscarAsync(), Agora);

        http.Pedidos.Should().Contain(p => p.Rota == "/fixtures" && p.Query.Contains("ids=1180501-1180502"));
        book.MercadoAberto(new MarketId("af-1180501:1x2")).Should().BeFalse();
        fonte.PlacaresFinais.Should().ContainSingle().Which.Should().Match<PlacarFinal>(
            p => p.Jogo.Value == "af-1180501" && p.GolsMandante == 2 && p.GolsVisitante == 1);
    }

    [Fact]
    public async Task Para_de_paginar_as_odds_no_teto_configurado()
    {
        var http = ApiFalsa.Completa();
        http.Responder("/odds", _ => ApiFootballAmostras.Odds.Replace("\"total\": 1", "\"total\": 9"));
        var (fonte, _) = Fonte(http, o => o.MaxPaginasOdds = 2);

        await fonte.BuscarAsync();

        http.Pedidos.Where(p => p.Rota == "/odds").Select(p => p.Query).Should().HaveCount(2)
            .And.Contain(q => q.Contains("page=1")).And.Contain(q => q.Contains("page=2"));
    }

    // ---------- fallback ----------

    [Fact]
    public async Task Sem_chave_cai_no_simulado_sem_chamar_a_API()
    {
        var http = ApiFalsa.Completa();
        var (fonte, _) = Fonte(http, o => o.ApiKey = " ");
        var composta = ComFallback(fonte);

        var lote = await composta.BuscarAsync();

        http.Pedidos.Should().BeEmpty();
        composta.Nome.Should().Be("simulado");
        lote.Jogos.Should().Contain(j => j.Id.Value == "fla-cor");
    }

    [Fact]
    public async Task Cota_baixa_cai_no_simulado_gastando_so_o_status()
    {
        var http = ApiFalsa.Completa(usadas: 95); // 5 restantes < minimo 10
        var (fonte, _) = Fonte(http);
        var composta = ComFallback(fonte);

        await composta.BuscarAsync();

        http.Pedidos.Select(p => p.Rota).Should().Equal("/status"); // /status nao conta na cota
        composta.Nome.Should().Be("simulado");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, ApiFootballAmostras.ErroChave)]
    [InlineData(HttpStatusCode.OK, "isto nao e json")]
    public async Task Erro_da_API_cai_no_simulado(HttpStatusCode status, string corpo)
    {
        var http = ApiFalsa.Completa();
        http.Responder("/status", _ => corpo, status);
        var composta = ComFallback(Fonte(http).Fonte);

        var lote = await composta.BuscarAsync();

        composta.Nome.Should().Be("simulado");
        lote.Jogos.Should().HaveCount(8);
    }

    [Fact]
    public async Task Fallback_desligado_propaga_o_erro()
    {
        var (fonte, _) = Fonte(ApiFalsa.Completa(usadas: 100));
        var composta = ComFallback(fonte, fallbackSimulado: false);

        await composta.Invoking(c => c.BuscarAsync()).Should().ThrowAsync<FonteIndisponivelException>();
    }

    [Fact]
    public async Task Depois_de_um_lote_real_a_falha_mantem_o_book_real_sem_misturar_o_simulado()
    {
        var http = ApiFalsa.Completa();
        var relogio = new RelogioFixo(Agora);
        var book = new PriceBook(new RelogioFixo(Agora));
        var atualizador = new AtualizadorPrecos(ComFallback(Fonte(http).Fonte), book, relogio);
        await atualizador.AtualizarPrecosAsync();

        http.Responder("/status", _ => "{}", HttpStatusCode.ServiceUnavailable);
        await atualizador.Invoking(a => a.AtualizarPrecosAsync()).Should().ThrowAsync<ApiFootballException>();

        book.Listar().Select(j => j.Jogo.Id.Value).Should().Equal("af-1180501", "af-1180502");
        atualizador.Fonte.Should().Be("api-football");
    }

    [Fact]
    public async Task Quando_a_fonte_real_volta_o_book_simulado_e_trocado_inteiro()
    {
        var http = ApiFalsa.Completa();
        http.Responder("/status", _ => "{}", HttpStatusCode.ServiceUnavailable);
        var book = new PriceBook(new RelogioFixo(Agora));
        var atualizador = new AtualizadorPrecos(ComFallback(Fonte(http).Fonte), book, new RelogioFixo(Agora));

        (await atualizador.AtualizarPrecosAsync()).Fonte.Should().Be("simulado");
        book.Contagem().Jogos.Should().Be(8);

        http.Responder("/status", _ => ApiFootballAmostras.Status(13));
        (await atualizador.AtualizarPrecosAsync()).Fonte.Should().Be("api-football");

        book.Listar().Select(j => j.Jogo.Id.Value).Should().Equal("af-1180501", "af-1180502");
        book.ObterPreco(new SelectionId("fla-cor:1x2:casa")).Should().BeNull();
    }

    // ---------- registro (Feed:Fonte) ----------

    [Fact]
    public void Padrao_e_o_simulado_e_valor_invalido_e_recusado()
    {
        static IServiceProvider Montar(string? fonte)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Feed:Fonte"] = fonte })
                .Build();
            var services = new ServiceCollection();
            services.AddLogging();
            new IngestaoModule().RegistrarServicos(services, config);
            return services.BuildServiceProvider();
        }

        Montar(null).GetRequiredService<IOddsFeedSource>().Should().BeOfType<FeedSimulado>();
        Montar("Simulado").GetRequiredService<IOddsFeedSource>().Should().BeOfType<FeedSimulado>();
        Montar("apifootball").GetRequiredService<IOddsFeedSource>().Should().BeOfType<FonteOddsComFallback>();
        FluentActions.Invoking(() => Montar("api-futebol")).Should().Throw<InvalidOperationException>()
            .WithMessage("*Feed:Fonte*");
    }

    // ---------- apoio ----------

    private static (ApiFootballFeedSource Fonte, ApiFootballClient Cliente) Fonte(ApiFalsa http, Action<ApiFootballOpcoes>? ajuste = null)
    {
        var opcoes = new ApiFootballOpcoes { ApiKey = "chave-de-teste", BookmakerId = 8 };
        ajuste?.Invoke(opcoes);
        var relogio = new RelogioFixo(Agora);
        var cliente = new ApiFootballClient(http, Options.Create(opcoes), relogio);
        return (new ApiFootballFeedSource(cliente, Options.Create(opcoes), relogio, NullLogger<ApiFootballFeedSource>.Instance), cliente);
    }

    private static FonteOddsComFallback ComFallback(IOddsFeedSource real, bool fallbackSimulado = true)
        => new(real, new FeedSimulado(new RelogioFixo(Agora)), fallbackSimulado, NullLogger<FonteOddsComFallback>.Instance);

    /// <summary>API-Football falsa: responde por rota e grava cada pedido (rota, query, header da chave).</summary>
    private sealed class ApiFalsa : HttpMessageHandler, IHttpClientFactory
    {
        public sealed record Pedido(string Rota, string Query, string? Chave);

        private readonly Dictionary<string, (Func<string, string> Corpo, HttpStatusCode Status)> _rotas = new();
        public List<Pedido> Pedidos { get; } = new();

        public static ApiFalsa Completa(int usadas = 13)
        {
            var api = new ApiFalsa();
            api.Responder("/status", _ => ApiFootballAmostras.Status(usadas));
            api.Responder("/odds/bets", _ => ApiFootballAmostras.Bets);
            api.Responder("/odds/bookmakers", _ => ApiFootballAmostras.Bookmakers);
            api.Responder("/fixtures", q => q.Contains("next=") ? ApiFootballAmostras.Fixtures : ApiFootballAmostras.Vazio);
            api.Responder("/odds", _ => ApiFootballAmostras.Odds);
            return api;
        }

        public void Responder(string rota, Func<string, string> corpo, HttpStatusCode status = HttpStatusCode.OK)
            => _rotas[rota] = (corpo, status);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            uri.Host.Should().Be("v3.football.api-sports.io");
            request.Method.Should().Be(HttpMethod.Get);
            var chave = request.Headers.TryGetValues("x-apisports-key", out var v) ? v.Single() : null;
            Pedidos.Add(new Pedido(uri.AbsolutePath, uri.Query, chave));

            if (!_rotas.TryGetValue(uri.AbsolutePath, out var r))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var resposta = new HttpResponseMessage(r.Status) { Content = new StringContent(r.Corpo(uri.Query)) };
            if (uri.AbsolutePath != "/status")
            {
                // A cota diaria cai a cada chamada que conta.
                var contadas = Pedidos.Count(p => p.Rota != "/status");
                resposta.Headers.Add("x-ratelimit-requests-limit", "100");
                resposta.Headers.Add("x-ratelimit-requests-remaining", (90 - contadas).ToString());
                resposta.Headers.Add("X-RateLimit-Limit", "10");
                resposta.Headers.Add("X-RateLimit-Remaining", "9");
            }
            return Task.FromResult(resposta);
        }
    }
}
