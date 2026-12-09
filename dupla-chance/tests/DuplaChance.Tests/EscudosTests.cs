using System.Net;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.Escudos;
using DuplaChance.Ingestao.TheOddsApi;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Escudos sob demanda: slug, origem TheSportsDB (sobre HTTP falso, sem rede) e o cache.
public sealed class EscudosTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    private readonly SqliteConnection _conexao = new("DataSource=:memory:");
    private readonly RelogioFixo _relogio = new(Agora);

    public EscudosTests()
    {
        _conexao.Open();
        using var db = NovoDb();
        db.Database.EnsureCreated();
    }

    public void Dispose() => _conexao.Dispose();

    private EscudosDbContext NovoDb() => new(new DbContextOptionsBuilder<EscudosDbContext>()
        .UseSqlite(_conexao)
        .ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>()
        .Options);

    // ---------- slug ----------

    [Theory]
    [InlineData("Atlético-MG", "atletico-mg")]
    [InlineData("São Paulo", "sao-paulo")]
    [InlineData("  Grêmio  ", "gremio")]
    [InlineData("Manchester City", "manchester-city")]
    [InlineData("1. FC Köln", "1-fc-koln")]
    [InlineData("Paris Saint-Germain", "paris-saint-germain")]
    [InlineData("Ceará", "ceara")]
    [InlineData("ÉVIAN THONON", "evian-thonon")]
    [InlineData("Beşiktaş", "besiktas")]
    [InlineData("Wisła Kraków", "wisla-krakow")]
    [InlineData("Bayern München", "bayern-munchen")]
    public void Slug_e_minusculo_sem_acento_com_hifens(string nome, string esperado)
    {
        SlugEscudo.Slug(nome).Should().Be(esperado);
        SlugEscudo.Valida(esperado).Should().BeTrue();
    }

    [Fact]
    public void Url_e_relativa_a_API_e_chave_invalida_e_barrada()
    {
        SlugEscudo.Url("Flamengo").Should().Be("/api/escudos/flamengo");
        SlugEscudo.Url(null).Should().BeNull();
        SlugEscudo.Url(" - ").Should().BeNull();
        foreach (var ruim in new[] { "", "Flamengo", "fla--mengo", "-fla", "../etc", "fla.png", new string('a', 81) })
            SlugEscudo.Valida(ruim).Should().BeFalse(ruim);
    }

    // ---------- origem TheSportsDB ----------

    private const string BuscaFlamengo = """
    { "teams": [ { "idTeam": "134287", "strTeam": "Flamengo", "strSport": "Soccer", "strLeague": "Brazilian Serie A",
      "strBadge": "https://r2.thesportsdb.com/images/media/team/badge/syptwx1473538074.png",
      "strLogo": "https://r2.thesportsdb.com/images/media/team/logo/x.png" } ] }
    """;

    private static TheSportsDbFonteEscudo Fonte(HttpFalso http, Action<TheSportsDbOpcoes>? ajuste = null)
    {
        var o = new TheSportsDbOpcoes();
        ajuste?.Invoke(o);
        return new TheSportsDbFonteEscudo(http, Options.Create(o), NullLogger<TheSportsDbFonteEscudo>.Instance);
    }

    [Fact]
    public async Task Busca_pelo_nome_pega_o_strBadge_e_baixa_os_bytes()
    {
        var http = new HttpFalso()
            .Json("/api/v1/json/123/searchteams.php", BuscaFlamengo)
            .Imagem("/images/media/team/badge/syptwx1473538074.png", Png);

        var escudo = await Fonte(http).ResolverAsync("Flamengo", "Brasileirão Série A", default);

        escudo.Should().NotBeNull();
        escudo!.Bytes.Should().Equal(Png);
        escudo.ContentType.Should().Be("image/png");
        http.Pedidos[0].Should().Be("https://www.thesportsdb.com/api/v1/json/123/searchteams.php?t=Flamengo");
        http.Pedidos.Should().HaveCount(2);
    }

    [Fact]
    public async Task Sem_strBadge_usa_o_strLogo()
    {
        var http = new HttpFalso()
            .Json("/api/v1/json/123/searchteams.php", BuscaFlamengo.Replace("\"strBadge\": \"https://r2.thesportsdb.com/images/media/team/badge/syptwx1473538074.png\"", "\"strBadge\": \"\""))
            .Imagem("/images/media/team/logo/x.png", Png);

        (await Fonte(http).ResolverAsync("Flamengo", null, default))!.Bytes.Should().Equal(Png);
    }

    [Fact]
    public async Task Time_que_a_origem_nao_conhece_e_null()
    {
        var http = new HttpFalso().Json("/api/v1/json/123/searchteams.php", """{ "teams": null }""");

        (await Fonte(http).ResolverAsync("Time Inventado FC", null, default)).Should().BeNull();
    }

    [Fact]
    public async Task Override_busca_pelo_id_e_aceita_a_chave_com_acento()
    {
        var http = new HttpFalso()
            .Json("/api/v1/json/123/lookupteam.php", BuscaFlamengo.Replace("134287", "999"))
            .Imagem("/images/media/team/badge/syptwx1473538074.png", Png);
        var fonte = Fonte(http, o => o.IdsPorTime = new() { ["Atlético-MG"] = "999" });

        var escudo = await fonte.ResolverAsync("Atlético-MG", null, default);

        escudo.Should().NotBeNull();
        http.Pedidos[0].Should().EndWith("/lookupteam.php?id=999");
        http.Pedidos.Should().NotContain(p => p.Contains("searchteams"));
        fonte.Overrides.Keys.Should().Equal("atletico-mg");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "image/png")]
    [InlineData(HttpStatusCode.Forbidden, "image/png")]
    [InlineData(HttpStatusCode.OK, "text/html")]
    public async Task Download_que_nao_e_imagem_2xx_e_null(HttpStatusCode status, string tipo)
    {
        var http = new HttpFalso()
            .Json("/api/v1/json/123/searchteams.php", BuscaFlamengo)
            .Imagem("/images/media/team/badge/syptwx1473538074.png", Png, status, tipo);

        (await Fonte(http).ResolverAsync("Flamengo", null, default)).Should().BeNull();
    }

    [Fact]
    public async Task Imagem_fora_dos_hosts_permitidos_nem_e_baixada()
    {
        // strBadge apontando para um endereco interno (dado comunitario adulterado): SSRF barrado.
        var http = new HttpFalso().Json("/api/v1/json/123/searchteams.php",
            BuscaFlamengo.Replace("https://r2.thesportsdb.com/images/media/team/badge/syptwx1473538074.png", "https://169.254.169.254/latest/meta-data"));

        (await Fonte(http).ResolverAsync("Flamengo", null, default)).Should().BeNull();
        http.Pedidos.Should().ContainSingle(); // so a busca
    }

    [Fact]
    public async Task Imagem_maior_que_o_teto_e_descartada()
    {
        var http = new HttpFalso()
            .Json("/api/v1/json/123/searchteams.php", BuscaFlamengo)
            .Imagem("/images/media/team/badge/syptwx1473538074.png", new byte[2000]);

        (await Fonte(http, o => o.TamanhoMaximoBytes = 1000).ResolverAsync("Flamengo", null, default)).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Limite_ou_erro_da_origem_lanca_indisponivel(HttpStatusCode status)
    {
        var http = new HttpFalso().Json("/api/v1/json/123/searchteams.php", "error code: 1015", status);

        await Fonte(http).Invoking(f => f.ResolverAsync("Flamengo", null, default))
            .Should().ThrowAsync<EscudoOrigemIndisponivelException>();
    }

    [Fact]
    public void Entre_homonimos_prefere_futebol_nome_identico_e_a_liga_parecida()
    {
        TheSportsDbFonteEscudo.TimeTsdb T(string id, string nome, string esporte, string liga) => new(id, nome, esporte, liga, "b", null);
        var times = new[]
        {
            T("1", "Arsenal", "Basketball", "Some League"),
            T("2", "Arsenal Tula", "Soccer", "Russian Premier League"),
            T("3", "Arsenal", "Soccer", "Argentinian Primera"),
            T("4", "Arsenal", "Soccer", "English Premier League"),
        };

        TheSportsDbFonteEscudo.Escolher(times, "Arsenal", "Premier League")!.IdTeam.Should().Be("4");
        TheSportsDbFonteEscudo.Escolher(times, "Arsenal", null)!.IdTeam.Should().Be("3");
        TheSportsDbFonteEscudo.Escolher([T("1", "Arsenal", "Basketball", "x")], "Arsenal", null).Should().BeNull();
    }

    // ---------- cache ----------

    private sealed class OrigemFalsa : IFonteEscudo, IFonteEscudoLiga
    {
        public int Chamadas;
        public Func<string, EscudoResolvido?> Resposta = _ => new EscudoResolvido(Png, "image/png");
        public TimeSpan Atraso = TimeSpan.Zero;
        public readonly List<LigaParaEscudo> PedidosLiga = new();

        public async Task<EscudoResolvido?> ResolverAsync(string nomeTime, string? liga, CancellationToken ct)
        {
            Interlocked.Increment(ref Chamadas);
            if (Atraso > TimeSpan.Zero) await Task.Delay(Atraso, ct);
            return Resposta(nomeTime);
        }

        public Task<EscudoResolvido?> ResolverLigaAsync(LigaParaEscudo liga, CancellationToken ct)
        {
            Interlocked.Increment(ref Chamadas);
            lock (PedidosLiga) PedidosLiga.Add(liga);
            return Task.FromResult(Resposta(liga.Nome));
        }
    }

    private sealed class CatalogoFixo(params string[] nomes) : ICatalogoTimes
    {
        public (string Nome, string? Liga)? Buscar(string chave)
            => nomes.FirstOrDefault(n => SlugEscudo.Slug(n) == chave) is { } n ? (n, "Liga") : null;
    }

    private static readonly TravasEscudo Travas = new();

    private CacheEscudos Cache(OrigemFalsa origem, EscudosDbContext? db = null, ICatalogoTimes? catalogo = null)
        => new(db ?? NovoDb(), origem, catalogo ?? new CatalogoFixo("Flamengo", "São Paulo", "Time Inventado FC"),
            origem, new CatalogoLigasTheOddsApi(), Travas, _relogio, Options.Create(new EscudosOpcoes { TtlNegativoHoras = 24 }), NullLogger<CacheEscudos>.Instance);

    [Fact]
    public async Task Miss_busca_na_origem_grava_e_o_proximo_acesso_vem_do_cache()
    {
        var origem = new OrigemFalsa();

        var primeiro = await Cache(origem).ObterAsync("flamengo", default);
        var segundo = await Cache(origem).ObterAsync("flamengo", default);

        primeiro!.Bytes.Should().Equal(Png);
        segundo!.ETag.Should().Be(primeiro.ETag).And.MatchRegex("^\"[0-9a-f]{32}\"$");
        origem.Chamadas.Should().Be(1);
        using var db = NovoDb();
        db.Escudos.Single().Should().BeEquivalentTo(new { Chave = "flamengo", Encontrado = true, ContentType = "image/png", AtualizadoEm = Agora });
    }

    [Fact]
    public async Task A_origem_recebe_o_nome_original_com_acento()
    {
        string? nome = null;
        var origem = new OrigemFalsa { Resposta = n => { nome = n; return null; } };

        await Cache(origem).ObterAsync("sao-paulo", default);

        nome.Should().Be("São Paulo");
    }

    [Fact]
    public async Task Negativo_dentro_do_TTL_nao_chama_a_origem_e_depois_do_TTL_tenta_de_novo()
    {
        var origem = new OrigemFalsa { Resposta = _ => null };

        (await Cache(origem).ObterAsync("time-inventado-fc", default)).Should().BeNull();
        _relogio.Agora = Agora.AddHours(23);
        (await Cache(origem).ObterAsync("time-inventado-fc", default)).Should().BeNull();
        origem.Chamadas.Should().Be(1);

        _relogio.Agora = Agora.AddHours(24);
        origem.Resposta = _ => new EscudoResolvido(Png, "image/png");
        (await Cache(origem).ObterAsync("time-inventado-fc", default)).Should().NotBeNull();
        origem.Chamadas.Should().Be(2);
        using var db = NovoDb();
        db.Escudos.Single().Encontrado.Should().BeTrue();
    }

    [Fact]
    public async Task Falha_passageira_da_origem_nao_vira_cache_negativo()
    {
        var falha = true;
        var origem = new OrigemFalsa
        {
            Resposta = _ => falha ? throw new EscudoOrigemIndisponivelException("429") : new EscudoResolvido(Png, "image/png"),
        };

        (await Cache(origem).ObterAsync("flamengo", default)).Should().BeNull();
        using (var db = NovoDb()) db.Escudos.Should().BeEmpty();

        falha = false;
        (await Cache(origem).ObterAsync("flamengo", default)).Should().NotBeNull();
        origem.Chamadas.Should().Be(2);
    }

    [Theory]
    [InlineData("palmeiras")]          // valido, mas fora do catalogo (book/override)
    [InlineData("Flamengo")]           // nao e slug
    [InlineData("..%2Fsegredo")]
    public async Task Chave_desconhecida_ou_invalida_e_404_sem_tocar_origem_nem_banco(string chave)
    {
        var origem = new OrigemFalsa();

        (await Cache(origem).ObterAsync(chave, default)).Should().BeNull();

        origem.Chamadas.Should().Be(0);
        using var db = NovoDb();
        db.Escudos.Should().BeEmpty();
    }

    [Fact]
    public async Task Pedidos_simultaneos_do_mesmo_time_baixam_uma_vez_so()
    {
        // EF InMemory aqui: um contexto por pedido em paralelo (a conexao SQLite unica nao e thread-safe).
        var opcoes = new DbContextOptionsBuilder<EscudosDbContext>().UseInMemoryDatabase($"escudos-{Guid.NewGuid()}").Options;
        var origem = new OrigemFalsa { Atraso = TimeSpan.FromMilliseconds(50) };

        var resultados = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => Cache(origem, new EscudosDbContext(opcoes)).ObterAsync("flamengo", default))));

        resultados.Should().OnlyContain(r => r != null);
        origem.Chamadas.Should().Be(1);
    }

    [Fact]
    public async Task Catalogo_do_book_acha_o_nome_e_a_liga_pelo_slug_e_aceita_overrides()
    {
        var book = new PriceBook(_relogio);
        await new AtualizadorPrecos(new FeedSimulado(_relogio), book, _relogio).AtualizarPrecosAsync();
        var catalogo = new CatalogoTimesDoBook(book, ["time-so-no-override"]);

        catalogo.Buscar("atletico-mg").Should().Be(("Atlético-MG", "Brasileirão Série A"));
        catalogo.Buscar("manchester-city").Should().Be(("Manchester City", "Premier League"));
        catalogo.Buscar("time-so-no-override").Should().Be(("time-so-no-override", (string?)null));
        catalogo.Buscar("palmeiras-b").Should().BeNull();
    }

    // ---------- ligas ----------

    private const string LookupPremier = """
    { "leagues": [ { "idLeague": "4328", "strLeague": "English Premier League", "strSport": "Soccer",
      "strBadge": "https://r2.thesportsdb.com/images/media/league/badge/gasy9d1737743125.png", "strLogo": "" } ] }
    """;

    [Fact]
    public void Url_e_chave_de_liga_tem_namespace_proprio()
    {
        SlugEscudo.UrlLiga("premier-league").Should().Be("/api/escudos/liga/premier-league");
        SlugEscudo.UrlLiga(null).Should().BeNull();
        SlugEscudo.UrlLiga("../x").Should().BeNull();
        SlugEscudo.ChaveLiga("premier-league").Should().Be("liga:premier-league");
    }

    [Fact]
    public async Task Liga_do_mapa_vai_a_origem_pelo_id_grava_com_namespace_e_depois_vem_do_cache()
    {
        var origem = new OrigemFalsa();

        var primeiro = await Cache(origem).ObterLigaAsync("premier-league", default);
        var segundo = await Cache(origem).ObterLigaAsync("premier-league", default);

        primeiro!.Bytes.Should().Equal(Png);
        segundo!.ETag.Should().Be(primeiro.ETag);
        origem.PedidosLiga.Should().Equal(new LigaParaEscudo("Premier League", "4328"));
        using var db = NovoDb();
        db.Escudos.Single().Chave.Should().Be("liga:premier-league");
    }

    [Fact]
    public async Task Liga_e_time_com_o_mesmo_slug_nao_colidem()
    {
        var origem = new OrigemFalsa { Resposta = n => new EscudoResolvido(n == "LaLiga" ? [1, 1] : [2, 2], "image/png") };

        var liga = await Cache(origem).ObterLigaAsync("laliga", default);
        var time = await Cache(origem, catalogo: new CatalogoFixo("LALIGA")).ObterAsync("laliga", default);

        liga!.Bytes.Should().Equal(1, 1);
        time!.Bytes.Should().Equal(2, 2);
        using var db = NovoDb();
        db.Escudos.Select(e => e.Chave).Should().BeEquivalentTo("laliga", "liga:laliga");
    }

    [Theory]
    [InlineData("brasileirao")]
    [InlineData("Premier-League")]
    [InlineData("liga:premier-league")]
    public async Task Liga_fora_do_mapa_ou_invalida_e_null_sem_tocar_origem_nem_banco(string slug)
    {
        var origem = new OrigemFalsa();

        (await Cache(origem).ObterLigaAsync(slug, default)).Should().BeNull();

        origem.Chamadas.Should().Be(0);
        using var db = NovoDb();
        db.Escudos.Should().BeEmpty();
    }

    [Fact]
    public async Task Origem_de_liga_com_id_usa_o_lookupleague_e_baixa_o_strBadge()
    {
        var http = new HttpFalso()
            .Json("/api/v1/json/123/lookupleague.php", LookupPremier)
            .Imagem("/images/media/league/badge/gasy9d1737743125.png", Png);

        var badge = await Fonte(http).ResolverLigaAsync(new("Premier League", "4328"), default);

        badge!.Bytes.Should().Equal(Png);
        http.Pedidos[0].Should().EndWith("/lookupleague.php?id=4328");
        http.Pedidos.Should().NotContain(p => p.Contains("all_leagues"));
    }

    [Fact]
    public async Task Origem_de_liga_sem_id_acha_pelo_nome_alternativo_e_depois_faz_o_lookup()
    {
        var http = new HttpFalso()
            .Json("/api/v1/json/123/all_leagues.php", """
                { "leagues": [
                  { "idLeague": "1", "strLeague": "Premier League", "strSport": "Basketball" },
                  { "idLeague": "4328", "strLeague": "English Premier League", "strSport": "Soccer", "strLeagueAlternate": "Premier League, EPL" } ] }
                """)
            .Json("/api/v1/json/123/lookupleague.php", LookupPremier)
            .Imagem("/images/media/league/badge/gasy9d1737743125.png", Png);

        (await Fonte(http).ResolverLigaAsync(new("Premier League", null), default))!.Bytes.Should().Equal(Png);
        http.Pedidos[1].Should().EndWith("/lookupleague.php?id=4328");
    }

    [Fact]
    public async Task Badge_de_liga_fora_da_allowlist_de_hosts_e_null()
    {
        var http = new HttpFalso()
            .Json("/api/v1/json/123/lookupleague.php", LookupPremier.Replace("r2.thesportsdb.com", "169.254.169.254"));

        (await Fonte(http).ResolverLigaAsync(new("Premier League", "4328"), default)).Should().BeNull();
        http.Pedidos.Should().HaveCount(1); // nem tentou baixar
    }

    [Fact]
    public async Task Badge_com_override_baixa_direto_a_url_fixa_sem_lookup()
    {
        var http = new HttpFalso()
            .Imagem("/images/media/league/badge/facv1u1742998896.png", Png);
        var champions = new CatalogoLigasTheOddsApi().Buscar("champions-league")!;

        var badge = await Fonte(http).ResolverLigaAsync(champions, default);

        badge!.Bytes.Should().Equal(Png);
        http.Pedidos.Should().Equal(LigasTheOddsApi.BadgeChampions); // so o download: nada de lookupleague
    }

    [Fact]
    public async Task Override_fora_da_allowlist_e_null_sem_baixar()
    {
        var http = new HttpFalso();

        var badge = await Fonte(http).ResolverLigaAsync(new("X", "1", "https://169.254.169.254/badge.png"), default);

        badge.Should().BeNull();
        http.Pedidos.Should().BeEmpty();
    }

    [Fact]
    public void Champions_e_Liga_Europa_tem_override_e_o_host_esta_na_allowlist()
    {
        var hosts = new TheSportsDbOpcoes().HostsImagem;
        hosts.Should().Contain("upload.wikimedia.org");
        foreach (var slug in new[] { "champions-league", "liga-europa" })
        {
            var url = new Uri(LigasTheOddsApi.PorSlug(slug)!.BadgeUrlOverride!);
            url.Scheme.Should().Be("https");
            hosts.Should().Contain(url.Host);
        }
        LigasTheOddsApi.PorSlug("premier-league")!.BadgeUrlOverride.Should().BeNull();
    }

    [Fact]
    public void HttpClient_de_escudos_manda_User_Agent_generico()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        new IngestaoModule().RegistrarServicos(services, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Banco:EmMemoria"] = "true" }).Build());
        using var sp = services.BuildServiceProvider();

        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(TheSportsDbFonteEscudo.NomeHttpClient);

        // O Wikimedia responde 403 sem User-Agent.
        http.DefaultRequestHeaders.UserAgent.ToString().Should().Be(TheSportsDbFonteEscudo.UserAgent);
    }

    [Fact]
    public async Task Liga_sem_badge_na_origem_e_null()
    {
        var http = new HttpFalso().Json("/api/v1/json/123/lookupleague.php",
            """{ "leagues": [ { "idLeague": "4328", "strLeague": "x", "strSport": "Soccer", "strBadge": null, "strLogo": "" } ] }""");

        (await Fonte(http).ResolverLigaAsync(new("Premier League", "4328"), default)).Should().BeNull();
    }

    /// <summary>HTTP falso por caminho; grava a URL de cada pedido.</summary>
    private sealed class HttpFalso : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _rotas = new();
        public List<string> Pedidos { get; } = new();

        public HttpFalso Json(string caminho, string corpo, HttpStatusCode status = HttpStatusCode.OK)
        {
            _rotas[caminho] = () => new HttpResponseMessage(status) { Content = new StringContent(corpo) };
            return this;
        }

        public HttpFalso Imagem(string caminho, byte[] bytes, HttpStatusCode status = HttpStatusCode.OK, string tipo = "image/png")
        {
            _rotas[caminho] = () =>
            {
                var r = new HttpResponseMessage(status) { Content = new ByteArrayContent(bytes) };
                r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(tipo);
                return r;
            };
            return this;
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Pedidos.Add(request.RequestUri!.ToString());
            request.Method.Should().Be(HttpMethod.Get);
            return Task.FromResult(_rotas.TryGetValue(request.RequestUri.AbsolutePath, out var r)
                ? r()
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
