using System.Net;
using System.Net.Http.Json;
using DuplaChance.Ingestao;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DuplaChance.Api.Tests;

// Onda 2 / P1: cache de borda so no que e publico, igual para todos e pre-jogo; o resto no-store.
[Collection(ColecaoApi.Nome)]
public sealed class CacheBordaHttpTests
{
    private const string Borda = "public, s-maxage=30, stale-while-revalidate=60";
    private readonly ApiFixture _api;

    public CacheBordaHttpTests(ApiFixture api) => _api = api;

    [Theory]
    [InlineData("/api/vitrine")]
    [InlineData("/api/vitrine/esportes")]
    [InlineData("/api/vitrine/esporte/futebol")]
    [InlineData("/api/vitrine/ligas?esporte=futebol")]
    [InlineData("/api/vitrine/busca?q=fla")]
    [InlineData("/api/vitrine/jogos/fla-cor/sugerida")]
    [InlineData("/api/ingestao/precos?jogo=fla-cor")]
    [InlineData("/api/ingestao/precos?liga=soccer_brazil_campeonato&limite=31")]
    [InlineData("/api/ingestao/precos?esporte=futebol&destaque=true&limite=6")]
    public async Task Rotas_publicas_pre_jogo_saem_com_cache_de_borda(string rota)
    {
        var r = await _api.Http().GetAsync(rota);

        r.IsSuccessStatusCode.Should().BeTrue();
        r.Headers.CacheControl!.ToString().Should().Be(Borda);
    }

    [Fact]
    public async Task Rotas_por_usuario_de_gestao_e_erros_nunca_sao_guardadas()
    {
        var cliente = await _api.NovoClienteAsync();
        var casos = new (string Token, string Rota)[]
        {
            (cliente.Token, "/api/bilhetes"),
            (cliente.Token, $"/api/carteira/{cliente.ClienteId}/saldo"),
            (cliente.Token, "/api/identidade/eu"),
            (_api.TokenGerente, "/api/risco/parametros"),
            ("", "/api/bilhetes"), // 401
            ("", "/api/vitrine/esporte/curling"), // 404 de rota cacheavel
        };
        foreach (var (token, rota) in casos)
        {
            var r = await _api.Http(token == "" ? null : token).GetAsync(rota);
            r.Headers.CacheControl!.NoStore.Should().BeTrue(rota);
            r.Headers.CacheControl.SharedMaxAge.Should().BeNull(rota);
        }

        var aposta = await _api.Http(cliente.Token).PostAsJsonAsync("/api/apostas", new { });
        aposta.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task Precos_com_jogo_ao_vivo_nunca_vao_para_a_borda()
    {
        using var fabrica = ApiFixture.CriarFabrica(limiteLoginPorIp: 100_000);
        var book = fabrica.Services.GetRequiredService<PriceBook>();
        var agora = DateTimeOffset.UtcNow;
        var f = new FixtureId("ao-vivo-1");
        var m = new MarketId("ao-vivo-1:1x2");
        var s = new SelectionId("ao-vivo-1:1x2:casa");
        book.Atualizar(new LoteOdds(
            [new Fixture(f, "simulado:soccer_epl", "Arsenal", "Chelsea", agora.AddMinutes(-20), FixtureStatus.Live, "Premier League", "Inglaterra")],
            [new Market(m, f, "1x2", "Resultado", PriceState.Open, AoVivo: true)],
            [new Selection(s, m, "Arsenal")],
            [new Price(s, 2.1m, PriceState.Open, 1, agora)]), agora);
        var http = fabrica.CreateClient();

        (await http.GetAsync("/api/ingestao/precos?jogo=ao-vivo-1")).Headers.CacheControl!.NoStore.Should().BeTrue();
        (await http.GetAsync("/api/ingestao/precos?liga=soccer_epl")).Headers.CacheControl!.NoStore.Should().BeTrue("a liga tem jogo ao vivo");
        (await http.GetAsync("/api/ingestao/precos?jogo=fla-cor")).Headers.CacheControl!.ToString().Should().Be(Borda, "so pre-jogo");
    }

    [Fact]
    public async Task Stream_de_precos_nao_e_guardado()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var r = await _api.Http().GetAsync("/api/ingestao/precos/stream", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        r.Headers.CacheControl?.SharedMaxAge.Should().BeNull();
        (r.Headers.CacheControl?.NoStore == true || r.Headers.CacheControl?.NoCache == true).Should().BeTrue();
    }
}
