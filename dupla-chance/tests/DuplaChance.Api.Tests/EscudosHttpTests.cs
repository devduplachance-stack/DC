using System.Net;
using DuplaChance.Ingestao.Escudos;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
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

    private static WebApplicationFactory<Program> Api(OrigemFalsa origem)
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
}
