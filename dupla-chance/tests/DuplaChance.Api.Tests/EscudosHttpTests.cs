using System.Net;
using DuplaChance.Ingestao.Escudos;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace DuplaChance.Api.Tests;

// GET /api/escudos/{chave}: cache -> origem, com a origem FALSA (sem rede). Na colecao da suite (em serie):
// APIs do mesmo processo dividem o banco InMemory, por isso cada teste usa times diferentes.
[Collection(ColecaoApi.Nome)]
public sealed class EscudosHttpTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 9, 9, 9];

    private sealed class OrigemFalsa : IFonteEscudo, IFonteEscudoLiga
    {
        public readonly List<string> Pedidos = new();

        public Task<EscudoResolvido?> ResolverLigaAsync(LigaParaEscudo liga, CancellationToken ct)
        {
            lock (Pedidos) Pedidos.Add("liga:" + liga.Nome);
            return Task.FromResult<EscudoResolvido?>(new EscudoResolvido(Png, "image/png"));
        }

        public Task<EscudoResolvido?> ResolverAsync(string nomeTime, string? liga, CancellationToken ct)
        {
            lock (Pedidos) Pedidos.Add(nomeTime);
            return Task.FromResult(nomeTime == "Flamengo" ? new EscudoResolvido(Png, "image/png") : null);
        }
    }

    private static WebApplicationFactory<Program> Api<T>(T origem) where T : class, IFonteEscudo, IFonteEscudoLiga
        => ApiFixture.CriarFabrica(limiteLoginPorIp: 100_000).WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IFonteEscudo>();
            s.AddSingleton<IFonteEscudo>(origem);
            s.RemoveAll<IFonteEscudoLiga>();
            s.AddSingleton<IFonteEscudoLiga>(origem);
        }));

    [Fact]
    public async Task Escudo_sai_sem_login_com_tipo_cache_e_ETag_e_o_If_None_Match_recebe_304()
    {
        var origem = new OrigemFalsa();
        using var api = Api(origem);
        var http = api.CreateClient();

        var r = await http.GetAsync("/api/escudos/flamengo");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        r.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        (await r.Content.ReadAsByteArrayAsync()).Should().Equal(Png);
        r.Headers.CacheControl!.Public.Should().BeTrue();
        r.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromDays(7));
        var etag = r.Headers.ETag;
        etag.Should().NotBeNull();

        var condicional = new HttpRequestMessage(HttpMethod.Get, "/api/escudos/flamengo");
        condicional.Headers.IfNoneMatch.Add(etag!);
        var r304 = await http.SendAsync(condicional);

        r304.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await r304.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        origem.Pedidos.Count(p => p == "Flamengo").Should().BeLessThanOrEqualTo(1); // o resto veio do cache
    }

    [Fact]
    public async Task Sem_escudo_na_origem_responde_404_e_o_segundo_pedido_nem_chama_a_origem()
    {
        var origem = new OrigemFalsa();
        using var api = Api(origem);
        var http = api.CreateClient();

        var r1 = await http.GetAsync("/api/escudos/corinthians");
        var r2 = await http.GetAsync("/api/escudos/corinthians");

        r1.StatusCode.Should().Be(HttpStatusCode.NotFound);
        r2.StatusCode.Should().Be(HttpStatusCode.NotFound);
        r1.Headers.CacheControl!.MaxAge.Should().Be(TimeSpan.FromMinutes(5));
        origem.Pedidos.Should().Equal("Corinthians"); // o 2o foi o cache negativo
    }

    [Theory]
    [InlineData("/api/escudos/time-que-nao-esta-no-book")]
    [InlineData("/api/escudos/Flamengo")]
    [InlineData("/api/escudos/fla.png")]
    public async Task Chave_fora_do_book_ou_invalida_e_404_sem_chamar_a_origem(string url)
    {
        var origem = new OrigemFalsa();
        using var api = Api(origem);

        (await api.CreateClient().GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        origem.Pedidos.Should().BeEmpty();
    }

    [Fact]
    public async Task Badge_de_liga_do_mapa_sai_sem_login_pela_rota_de_liga()
    {
        var origem = new OrigemFalsa();
        using var api = Api(origem);

        var r = await api.CreateClient().GetAsync("/api/escudos/liga/ligue-1");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        r.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        r.Headers.CacheControl!.MaxAge.Should().Be(TimeSpan.FromDays(7));
        origem.Pedidos.Should().Equal("liga:Ligue 1");
    }

    [Theory]
    [InlineData("/api/escudos/liga/liga-inventada")]
    [InlineData("/api/escudos/liga/Ligue-1")]
    public async Task Liga_fora_do_mapa_e_404_sem_chamar_a_origem(string url)
    {
        var origem = new OrigemFalsa();
        using var api = Api(origem);

        (await api.CreateClient().GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        origem.Pedidos.Should().BeEmpty();
    }

    [Fact]
    public async Task Rota_de_escudos_fica_fora_do_OpenAPI()
    {
        using var api = Api(new OrigemFalsa());
        var doc = await api.CreateClient().GetStringAsync("/swagger/v1/swagger.json");

        doc.Should().NotContain("/api/escudos");
    }

    [Fact]
    public async Task Precos_so_publicam_escudo_conhecido_e_o_pre_aquecimento_descobre_os_do_book()
    {
        var origem = new OrigemFalsa();
        using var api = Api(origem);
        var http = api.CreateClient();
        async Task<System.Text.Json.JsonElement> Jogo(string id) => (await ApiFixture.LerAsync(await http.GetAsync($"/api/ingestao/precos?jogo={id}"))).EnumerateArray().Single();

        var antes = await Jogo("fla-cor");
        antes.GetProperty("mandanteLogoUrl").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null, "ainda nao se sabe se existe: nada de <img> que pode dar 404");

        var aquecimento = api.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<PreAquecimentoEscudos>().Single();
        aquecimento.Pendentes().Should().Contain(["flamengo", "corinthians"]);
        await aquecimento.AquecerAsync(CancellationToken.None);

        var depois = await Jogo("fla-cor");
        depois.GetProperty("mandanteLogoUrl").GetString().Should().Be("/api/escudos/flamengo", "a origem tem: passa a ser publicado");
        depois.GetProperty("visitanteLogoUrl").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null, "a origem nao tem: fica no brasao, sem 404");
        aquecimento.Pendentes().Should().NotContain(["flamengo", "corinthians"], "ja decididos: nao consulta de novo");

        var pedidos = origem.Pedidos.Count;
        (await http.GetAsync("/api/escudos/flamengo")).StatusCode.Should().Be(HttpStatusCode.OK);
        origem.Pedidos.Count.Should().Be(pedidos, "o escudo conhecido sai da memoria");
    }

    // Origem que conhece TODO time e liga: o teste so olha a ordem e se ficou quente, nao a falta de escudo.
    private sealed class OrigemCompleta : IFonteEscudo, IFonteEscudoLiga
    {
        public readonly List<string> Pedidos = new();

        public Task<EscudoResolvido?> ResolverLigaAsync(LigaParaEscudo liga, CancellationToken ct)
        {
            lock (Pedidos) Pedidos.Add("liga:" + liga.Nome);
            return Task.FromResult<EscudoResolvido?>(new EscudoResolvido(Png, "image/png"));
        }

        public Task<EscudoResolvido?> ResolverAsync(string nomeTime, string? liga, CancellationToken ct)
        {
            lock (Pedidos) Pedidos.Add(nomeTime);
            return Task.FromResult<EscudoResolvido?>(new EscudoResolvido(Png, "image/png"));
        }
    }

    [Fact]
    public async Task No_startup_os_times_das_ligas_principais_ficam_com_escudo_quente_antes_dos_demais()
    {
        var origem = new OrigemCompleta();
        // Pre-aquecimento LIGADO (o fixture desliga) e sem espera entre pedidos: a origem e falsa, sem rede.
        using var api = Api(origem).WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Escudos:IntervaloPreAquecimentoSegundos"] = "3600",
                ["Escudos:EsperaEntreOrigemMs"] = "0",
            })));
        var http = api.CreateClient(); // sobe o host (e o pre-aquecimento)
        var aquecimento = api.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<PreAquecimentoEscudos>().Single();

        await aquecimento.LigasPrincipaisQuentes.WaitAsync(TimeSpan.FromSeconds(30));

        var vitrine = api.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<DuplaChance.Ingestao.Vitrine.VitrineOpcoes>>().Value;
        var book = api.Services.GetRequiredService<DuplaChance.Ingestao.PriceBook>().Listar();
        var principais = book.Where(j => vitrine.Posicao(DuplaChance.Ingestao.Esportes.SportKey(j.Jogo)) is not null).ToList();
        principais.Should().NotBeEmpty("o seed tem jogos das ligas principais");
        var conhecidos = api.Services.GetRequiredService<EscudosConhecidos>();
        var agora = DateTimeOffset.UtcNow;
        var chaves = principais.SelectMany(j => new[] { j.Jogo.MandanteLogoUrl, j.Jogo.VisitanteLogoUrl, j.Jogo.LigaLogoUrl })
            .Select(EscudosConhecidos.ChaveDaUrl).OfType<string>().Distinct().ToList();
        chaves.Should().NotBeEmpty();
        chaves.Should().OnlyContain(c => conhecidos.Decidido(c, agora), "times e ligas principais decididos logo apos o startup");

        // E publicados: o /precos de um jogo principal ja traz a URL do escudo (sem 404, direto da memoria).
        var jogo = principais.First(j => j.Jogo.MandanteLogoUrl is not null && conhecidos.Servido(EscudosConhecidos.ChaveDaUrl(j.Jogo.MandanteLogoUrl)!) is not null);
        var resposta = (await ApiFixture.LerAsync(await http.GetAsync($"/api/ingestao/precos?jogo={Uri.EscapeDataString(jogo.Jogo.Id.Value)}"))).EnumerateArray().Single();
        resposta.GetProperty("mandanteLogoUrl").GetString().Should().Be(jogo.Jogo.MandanteLogoUrl);

        // Ordem: nenhuma chave de fora das principais foi pedida antes da ultima das principais.
        var nomesPrincipais = principais.SelectMany(j => new[] { j.Jogo.Mandante, j.Jogo.Visitante }).ToHashSet();
        List<string> pedidos;
        lock (origem.Pedidos) pedidos = origem.Pedidos.ToList();
        var times = pedidos.Where(p => !p.StartsWith("liga:", StringComparison.Ordinal)).ToList();
        var ultimaPrincipal = times.FindLastIndex(nomesPrincipais.Contains);
        var primeiraOutra = times.FindIndex(t => !nomesPrincipais.Contains(t));
        if (ultimaPrincipal >= 0 && primeiraOutra >= 0)
            primeiraOutra.Should().BeGreaterThan(ultimaPrincipal, "as ligas principais vem primeiro na fila");
    }
}
