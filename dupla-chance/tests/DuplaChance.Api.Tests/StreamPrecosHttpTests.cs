using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

/// <summary>
/// SSE de precos ponta a ponta: anonimo conecta em /api/ingestao/precos/stream e recebe, na hora, a odd e
/// o mercado que mudaram (via rota de dev /api/ingestao/simular) e a reemissao do fator global.
/// </summary>
[Collection(ColecaoApi.Nome)]
public sealed class StreamPrecosHttpTests
{
    private const string Selecao = "pal-sao:1x2:casa";
    private const string Mercado = "pal-sao:1x2";
    private readonly ApiFixture _api;

    public StreamPrecosHttpTests(ApiFixture api) => _api = api;

    private sealed record Sse(string? Id, string Evento, JsonElement Dados);

    /// <summary>Le eventos SSE (ignora comentarios ": ...") ate achar um que satisfaca o filtro.</summary>
    private static async Task<Sse> Esperar(StreamReader leitor, Func<Sse, bool> filtro, CancellationToken ct)
    {
        string? id = null, evento = null, dados = null;
        while (true)
        {
            var linha = await leitor.ReadLineAsync(ct) ?? throw new EndOfStreamException("stream fechou");
            if (linha.Length == 0)
            {
                if (evento is not null && dados is not null)
                {
                    var e = new Sse(id, evento, JsonSerializer.Deserialize<JsonElement>(dados));
                    if (filtro(e)) return e;
                }
                id = evento = dados = null;
            }
            else if (linha.StartsWith("id: ")) id = linha[4..];
            else if (linha.StartsWith("event: ")) evento = linha[7..];
            else if (linha.StartsWith("data: ")) dados = linha[6..];
        }
    }

    private async Task<(HttpResponseMessage Resposta, StreamReader Leitor)> Conectar(string? ultimoId = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/ingestao/precos/stream");
        if (ultimoId is not null) req.Headers.Add("Last-Event-ID", ultimoId);
        var r = await _api.Http().SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        return (r, new StreamReader(await r.Content.ReadAsStreamAsync()));
    }

    private Task<HttpResponseMessage> Simular(object corpo)
        => _api.Http(_api.TokenGerente).PostAsJsonAsync("/api/ingestao/simular", corpo);

    [Fact]
    public async Task Anonimo_recebe_odd_e_mercado_que_mudam_na_hora()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (resposta, leitor) = await Conectar();
        using var _ = resposta;
        resposta.StatusCode.Should().Be(HttpStatusCode.OK);
        resposta.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");

        (await Simular(new { selecao = Selecao, odd = 2.22m })).StatusCode.Should().Be(HttpStatusCode.OK);
        var odd = await Esperar(leitor, e => e.Evento == "selecao" && e.Dados.GetProperty("selecao").GetString() == Selecao, cts.Token);
        odd.Dados.GetProperty("odd").GetDecimal().Should().Be(2.22m);
        odd.Dados.GetProperty("estado").GetString().Should().Be("Open");
        odd.Dados.GetProperty("mercado").GetString().Should().Be(Mercado);
        odd.Id.Should().NotBeNullOrEmpty();

        try
        {
            (await Simular(new { mercado = Mercado, mercadoAberto = false })).StatusCode.Should().Be(HttpStatusCode.OK);
            var fechado = await Esperar(leitor, e => e.Evento == "mercado", cts.Token);
            fechado.Dados.GetProperty("mercado").GetString().Should().Be(Mercado);
            fechado.Dados.GetProperty("aberto").GetBoolean().Should().BeFalse();
        }
        finally
        {
            (await Simular(new { mercado = Mercado, mercadoAberto = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        (await Esperar(leitor, e => e.Evento == "mercado", cts.Token)).Dados.GetProperty("aberto").GetBoolean().Should().BeTrue();

        // A odd do stream e a mesma de /api/ingestao/precos.
        var precos = await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/ingestao/precos"));
        precos.EnumerateArray().SelectMany(j => j.GetProperty("mercados").EnumerateArray())
            .SelectMany(m => m.GetProperty("selecoes").EnumerateArray())
            .Single(s => s.GetProperty("selecao").GetString() == Selecao)
            .GetProperty("odd").GetDecimal().Should().Be(2.22m);
    }

    [Fact]
    public async Task Fator_global_reemite_as_odds_ofertadas_no_stream()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var antes = await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/ingestao/precos"));
        var oddBase = antes.EnumerateArray().SelectMany(j => j.GetProperty("mercados").EnumerateArray())
            .SelectMany(m => m.GetProperty("selecoes").EnumerateArray())
            .Single(s => s.GetProperty("selecao").GetString() == Selecao).GetProperty("odd").GetDecimal();
        var (resposta, leitor) = await Conectar();
        using var _ = resposta;

        try
        {
            (await _api.Http(_api.TokenAdmin).PostAsJsonAsync("/api/backoffice/fator-odds", new { fatorPercentual = 10m }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            var e = await Esperar(leitor, x => x.Evento == "selecao" && x.Dados.GetProperty("selecao").GetString() == Selecao, cts.Token);
            e.Dados.GetProperty("odd").GetDecimal().Should().Be(Math.Max(1.01m, Math.Round(oddBase * 1.10m, 2)));
        }
        finally
        {
            (await _api.Http(_api.TokenAdmin).PostAsJsonAsync("/api/backoffice/fator-odds", new { fatorPercentual = 0m }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Last_Event_ID_de_outro_processo_recebe_recarregar()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (resposta, leitor) = await Conectar("epocaantiga-42");
        using var _ = resposta;

        (await Esperar(leitor, _ => true, cts.Token)).Evento.Should().Be("recarregar");
    }

    [Fact]
    public async Task Simular_e_so_para_gestao()
    {
        (await _api.Http().PostAsJsonAsync("/api/ingestao/simular", new { selecao = Selecao, odd = 2m }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var cliente = await _api.NovoClienteAsync();
        (await _api.Http(cliente.Token).PostAsJsonAsync("/api/ingestao/simular", new { selecao = Selecao, odd = 2m }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
