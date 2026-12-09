using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

/// <summary>
/// Fator global de odds pela API: so Admin le e altera; a odd de /api/ingestao/precos e a da aceitacao
/// mudam juntas; a mudanca vai para a auditoria. A API e compartilhada: cada teste volta o fator a 0.
/// </summary>
[Collection(ColecaoApi.Nome)]
public sealed class FatorOddsHttpTests
{
    private const string Rota = "/api/backoffice/fator-odds";
    private readonly ApiFixture _api;

    public FatorOddsHttpTests(ApiFixture api) => _api = api;

    private Task<HttpResponseMessage> Alterar(string? token, decimal fator)
        => _api.Http(token).PostAsJsonAsync(Rota, new { fatorPercentual = fator });

    /// <summary>Odd servida de uma selecao em /api/ingestao/precos.</summary>
    private async Task<decimal> OddServida(string selecao)
    {
        var precos = await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/ingestao/precos"));
        return precos.EnumerateArray()
            .SelectMany(j => j.GetProperty("mercados").EnumerateArray())
            .SelectMany(m => m.GetProperty("selecoes").EnumerateArray())
            .Single(s => s.GetProperty("selecao").GetString() == selecao)
            .GetProperty("odd").GetDecimal();
    }

    [Fact]
    public async Task So_admin_le_e_altera_o_fator()
    {
        var cliente = await _api.NovoClienteAsync();

        (await _api.Http().GetAsync(Rota)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Alterar(null, 5m)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _api.Http(_api.TokenGerente).GetAsync(Rota)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Alterar(_api.TokenGerente, 5m)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _api.Http(cliente.Token).GetAsync(Rota)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Alterar(cliente.Token, 5m)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var r = await _api.Http(_api.TokenAdmin).GetAsync(Rota);
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var corpo = await ApiFixture.LerAsync(r);
        corpo.GetProperty("fatorPercentual").GetDecimal().Should().Be(0m);
        corpo.GetProperty("minimo").GetDecimal().Should().Be(-50m);
        corpo.GetProperty("maximo").GetDecimal().Should().Be(50m);
    }

    [Fact]
    public async Task Fora_da_faixa_da_400_e_nada_muda()
    {
        var r = await Alterar(_api.TokenAdmin, 60m);

        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ApiFixture.LerAsync(r)).GetProperty("motivo").GetString().Should().Contain("faixa");
        var atual = await ApiFixture.LerAsync(await _api.Http(_api.TokenAdmin).GetAsync(Rota));
        atual.GetProperty("fatorPercentual").GetDecimal().Should().Be(0m);
    }

    [Fact]
    public async Task Alterar_muda_a_odd_servida_e_a_aceita_junto_e_audita()
    {
        var cliente = await _api.NovoClienteAsync();
        await _api.CreditarAsync(cliente.ClienteId, 100m);

        var corpoBase = await _api.CorpoApostaAsync(cliente.ClienteId, 10m);
        var selecao = JsonSerializer.SerializeToElement(corpoBase, ApiFixture.Json).GetProperty("selecoes")[0];
        var id = selecao.GetProperty("selecao").GetString()!;
        var oddBase = selecao.GetProperty("odd").GetDecimal();

        try
        {
            var r = await Alterar(_api.TokenAdmin, 10m);
            r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
            var estado = await ApiFixture.LerAsync(r);
            estado.GetProperty("fatorPercentual").GetDecimal().Should().Be(10m);
            estado.GetProperty("atualizadoPor").GetString().Should().Be("admin@duplachance.dev");

            var esperada = Math.Max(1.01m, Math.Round(oddBase * 1.10m, 2));
            (await OddServida(id)).Should().Be(esperada);

            // A odd base (vista antes da mudanca) agora e recusada; a servida e aceita.
            var recusada = await ApiFixture.LerAsync(await _api.Http(cliente.Token).PostAsJsonAsync("/api/apostas", corpoBase));
            recusada.GetProperty("motivo").GetString().Should().Be("odd mudou");

            var aceita = await _api.Http(cliente.Token).PostAsJsonAsync(
                "/api/apostas", await _api.CorpoApostaAsync(cliente.ClienteId, 10m));
            aceita.StatusCode.Should().Be(HttpStatusCode.OK, await aceita.Content.ReadAsStringAsync());
            (await ApiFixture.LerAsync(aceita)).GetProperty("oddTotal").GetDecimal().Should().Be(esperada);

            var trilha = await ApiFixture.LerAsync(
                await _api.Http(_api.TokenAdmin).GetAsync("/api/auditoria?acao=FatorOddsAlterado&limite=1"));
            var evento = trilha.EnumerateArray().Single();
            evento.GetProperty("atorPerfil").GetString().Should().Be("Admin");
            evento.GetProperty("clienteId").ValueKind.Should().Be(JsonValueKind.Null);
            evento.GetProperty("detalhes").GetProperty("anterior").GetString().Should().Be("0.00");
            evento.GetProperty("detalhes").GetProperty("novo").GetString().Should().Be("10.00");
        }
        finally
        {
            (await Alterar(_api.TokenAdmin, 0m)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await OddServida(id)).Should().Be(oddBase);
    }
}
