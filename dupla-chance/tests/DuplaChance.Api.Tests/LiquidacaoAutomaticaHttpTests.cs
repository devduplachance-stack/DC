using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DuplaChance.Ingestao;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DuplaChance.Api.Tests;

/// <summary>
/// Liquidacao automatica ponta a ponta pela API: aposta aceita em POST /api/apostas -> fim de jogo
/// publicado na fonte de resultados (como o encerrador do simulador faz) -> o cliente recebe "bilhete"
/// no SSE com o saldo novo, o bilhete aparece liquidado com o placar e a auditoria registra.
/// Jogo liv-mci: nenhum outro teste aposta nele (CorpoApostaAsync usa o primeiro jogo do book).
/// </summary>
[Collection(ColecaoApi.Nome)]
public sealed class LiquidacaoAutomaticaHttpTests
{
    private const string Jogo = "liv-mci";
    private const string Selecao = "liv-mci:1x2:fora";
    private readonly ApiFixture _api;

    public LiquidacaoAutomaticaHttpTests(ApiFixture api) => _api = api;

    private async Task<(decimal Odd, long Versao)> PrecoAsync(string selecao)
    {
        var jogos = await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/ingestao/precos"));
        var s = jogos.EnumerateArray().SelectMany(j => j.GetProperty("mercados").EnumerateArray())
            .SelectMany(m => m.GetProperty("selecoes").EnumerateArray())
            .Single(x => x.GetProperty("selecao").GetString() == selecao);
        return (s.GetProperty("odd").GetDecimal(), s.GetProperty("versao").GetInt64());
    }

    private static async Task<JsonElement> EsperarEvento(StreamReader leitor, string tipo, CancellationToken ct)
    {
        string? evento = null, dados = null;
        while (true)
        {
            var linha = await leitor.ReadLineAsync(ct) ?? throw new EndOfStreamException("stream fechou");
            if (linha.Length == 0)
            {
                if (evento == tipo && dados is not null) return JsonSerializer.Deserialize<JsonElement>(dados);
                evento = dados = null;
            }
            else if (linha.StartsWith("event: ")) evento = linha[7..];
            else if (linha.StartsWith("data: ")) dados = linha[6..];
        }
    }

    [Fact]
    public async Task Aposta_aceita_jogo_encerrado_credita_a_carteira_marca_o_bilhete_e_audita()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cliente = await _api.NovoClienteAsync();
        await _api.CreditarAsync(cliente.ClienteId, 500m);
        var (odd, versao) = await PrecoAsync(Selecao);

        var aposta = await _api.Http(cliente.Token).PostAsJsonAsync("/api/apostas", new
        {
            requestId = Guid.NewGuid().ToString("N"),
            tipo = "Simples",
            valor = 100m,
            selecoes = new[] { new { evento = Jogo, mercado = "liv-mci:1x2", selecao = Selecao, odd, versao } },
        });
        aposta.StatusCode.Should().Be(HttpStatusCode.OK, await aposta.Content.ReadAsStringAsync());
        var aceita = await ApiFixture.LerAsync(aposta);
        var bilheteId = aceita.GetProperty("bilheteId").GetGuid();
        var oddTravada = aceita.GetProperty("oddTotal").GetDecimal();
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(400m);

        // SSE do cliente (Bearer no cabecalho, como o front faz com fetch).
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/bilhetes/stream");
        using var stream = await _api.Http(cliente.Token).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        stream.StatusCode.Should().Be(HttpStatusCode.OK);
        stream.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        var leitor = new StreamReader(await stream.Content.ReadAsStreamAsync(cts.Token));
        (await leitor.ReadLineAsync(cts.Token)).Should().Be(": conectado"); // assinatura ativa

        // Fim de jogo: Liverpool 1 x 2 Manchester City -> "fora" ganha.
        _api.Servicos.GetRequiredService<FonteResultados>()
            .Publicar(new JogoEncerrado(new FixtureId(Jogo), 1, 2, StatusEncerramento.Encerrado));

        var premio = Math.Round(100m * oddTravada, 2, MidpointRounding.AwayFromZero);
        var evento = await EsperarEvento(leitor, "bilhete", cts.Token);
        evento.GetProperty("bilheteId").GetGuid().Should().Be(bilheteId);
        evento.GetProperty("status").GetString().Should().Be("Ganho");
        evento.GetProperty("valorPago").GetDecimal().Should().Be(premio);
        evento.GetProperty("saldo").GetDecimal().Should().Be(400m + premio);

        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(400m + premio);

        var bilhetes = await ApiFixture.LerAsync(await _api.Http(cliente.Token).GetAsync("/api/bilhetes"));
        var b = bilhetes.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == bilheteId);
        b.GetProperty("status").GetString().Should().Be("Ganho");
        b.GetProperty("valorPago").GetDecimal().Should().Be(premio);
        var s = b.GetProperty("selecoes")[0];
        s.GetProperty("resultado").GetString().Should().Be("Won");
        s.GetProperty("placarCasa").GetInt32().Should().Be(1);
        s.GetProperty("placarFora").GetInt32().Should().Be(2);

        var auditoria = await ApiFixture.LerAsync(await _api.Http(_api.TokenGerente)
            .GetAsync($"/api/auditoria?clienteId={cliente.ClienteId}&acao=BilheteLiquidado"));
        var registro = auditoria.EnumerateArray().Should().ContainSingle().Subject;
        registro.GetRawText().Should().Contain("Sistema").And.Contain(bilheteId.ToString());

        // Reprocessar o mesmo fim de jogo: nada muda.
        _api.Servicos.GetRequiredService<FonteResultados>()
            .Publicar(new JogoEncerrado(new FixtureId(Jogo), 1, 2, StatusEncerramento.Encerrado));
        await Task.Delay(300, cts.Token);
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(400m + premio);
    }

    [Fact]
    public async Task Stream_de_bilhetes_exige_cliente()
    {
        (await _api.Http().GetAsync("/api/bilhetes/stream")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _api.Http(_api.TokenGerente).GetAsync("/api/bilhetes/stream")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
