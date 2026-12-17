using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// Onda 1 da auditoria: idempotencia do cupom, compressao, rate limit das apostas e cabecalhos de seguranca.
[Collection(ColecaoApi.Nome)]
public sealed class OndaUmAuditoriaHttpTests
{
    private readonly ApiFixture _api;

    public OndaUmAuditoriaHttpTests(ApiFixture api) => _api = api;

    [Fact]
    public async Task Dois_envios_do_mesmo_cupom_com_o_mesmo_requestId_devolvem_o_mesmo_bilhete_e_debitam_uma_vez()
    {
        var cliente = await _api.NovoClienteAsync();
        await _api.CreditarAsync(cliente.ClienteId, 100m);
        var corpo = await _api.CorpoApostaAsync(cliente.ClienteId, 10m);
        var http = _api.Http(cliente.Token);

        // Duplo clique: dois envios simultaneos, depois um retry.
        var simultaneos = await Task.WhenAll(http.PostAsJsonAsync("/api/apostas", corpo), http.PostAsJsonAsync("/api/apostas", corpo));
        var retry = await http.PostAsJsonAsync("/api/apostas", corpo);

        var ids = new List<Guid>();
        foreach (var r in simultaneos.Append(retry))
        {
            r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
            ids.Add((await ApiFixture.LerAsync(r)).GetProperty("bilheteId").GetGuid());
        }
        ids.Distinct().Should().ContainSingle("o mesmo requestId e a mesma aposta");
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(90m, "debitou uma vez so");
    }

    [Theory]
    [InlineData("br")]
    [InlineData("gzip")]
    public async Task Resposta_json_grande_vem_comprimida(string codificacao)
    {
        var http = _api.Http();
        http.DefaultRequestHeaders.AcceptEncoding.ParseAdd(codificacao);

        var r = await http.GetAsync("/api/ingestao/precos");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        r.Content.Headers.ContentEncoding.Should().Equal(codificacao);
    }

    [Fact]
    public async Task Identidade_nao_e_comprimida_tokens_ficam_fora_do_alcance_de_ataques_de_compressao()
    {
        var http = _api.Http();
        http.DefaultRequestHeaders.AcceptEncoding.ParseAdd("br");

        var r = await http.PostAsJsonAsync("/api/identidade/login", new { login = "gerente@duplachance.dev", senha = "Gerente@dev123" });

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        r.Content.Headers.ContentEncoding.Should().BeEmpty();
    }

    [Fact]
    public async Task Toda_resposta_traz_os_cabecalhos_de_seguranca_e_sem_HSTS_fora_de_producao()
    {
        foreach (var rota in new[] { "/health/live", "/api/ingestao/precos", "/api/apostas" })
        {
            var r = await _api.Http().GetAsync(rota);
            r.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
            r.Headers.GetValues("X-Frame-Options").Should().Equal("DENY");
            r.Headers.GetValues("Referrer-Policy").Should().Equal("no-referrer");
            r.Headers.Contains("Strict-Transport-Security").Should().BeFalse("HSTS so em Producao");
        }
    }

    [Fact]
    public async Task Rajada_de_apostas_acima_do_limite_recebe_429_por_usuario()
    {
        var api = await ApiFixture.ComLimiteApostasAsync(3);
        try
        {
            var cliente = await api.NovoClienteAsync();
            await api.CreditarAsync(cliente.ClienteId, 100m);
            var http = api.Http(cliente.Token);

            var status = new List<HttpStatusCode>();
            for (var i = 0; i < 5; i++)
                status.Add((await http.PostAsJsonAsync("/api/apostas", await api.CorpoApostaAsync(cliente.ClienteId, 1m))).StatusCode);

            status.Take(3).Should().OnlyContain(s => s == HttpStatusCode.OK);
            status.Skip(3).Should().OnlyContain(s => s == HttpStatusCode.TooManyRequests);
            var negado = await http.PostAsJsonAsync("/api/apostas", await api.CorpoApostaAsync(cliente.ClienteId, 1m));
            negado.Headers.Contains("Retry-After").Should().BeTrue();
            (await ApiFixture.LerAsync(negado)).GetProperty("motivo").GetString().Should().Contain("muitas apostas");

            // Outro usuario tem a propria janela.
            var outro = await api.NovoClienteAsync();
            await api.CreditarAsync(outro.ClienteId, 100m);
            (await api.Http(outro.Token).PostAsJsonAsync("/api/apostas", await api.CorpoApostaAsync(outro.ClienteId, 1m))).StatusCode
                .Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await api.DisposeAsync();
        }
    }
}
