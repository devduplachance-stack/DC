using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// Cashout pela API, com o feed simulado (sem prob. justa publicada: a Ingestao de-viga o mercado).
[Collection(ColecaoApi.Nome)]
public sealed class CashoutHttpTests
{
    private readonly ApiFixture _api;

    public CashoutHttpTests(ApiFixture api) => _api = api;

    private async Task<(ClienteTeste Cliente, Guid Bilhete)> ApostaAbertaAsync(decimal valor = 20m)
    {
        var cliente = await _api.NovoClienteAsync();
        await _api.CreditarAsync(cliente.ClienteId, 100m);
        var (bilhete, _) = await _api.ApostarAsync(cliente, valor);
        return (cliente, bilhete);
    }

    [Fact]
    public async Task Cota_executa_credita_e_o_bilhete_fica_Cashout()
    {
        var (cliente, bilhete) = await ApostaAbertaAsync();
        var http = _api.Http(cliente.Token);

        var cotacao = await ApiFixture.LerAsync(await http.GetAsync($"/api/bilhetes/{bilhete}/cashout"));
        cotacao.GetProperty("disponivel").GetBoolean().Should().BeTrue(cotacao.ToString());
        var valor = cotacao.GetProperty("valor").GetDecimal();
        valor.Should().BeGreaterThan(0m).And.BeLessThan(20m * 30m);

        var r = await http.PostAsJsonAsync($"/api/bilhetes/{bilhete}/cashout", new { valor, versao = cotacao.GetProperty("versao").GetString() });

        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        var feito = await ApiFixture.LerAsync(r);
        feito.GetProperty("status").GetString().Should().Be("Cashout");
        feito.GetProperty("valorPago").GetDecimal().Should().Be(valor);
        feito.GetProperty("saldo").GetDecimal().Should().Be(80m + valor);
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(80m + valor);

        var lista = await ApiFixture.LerAsync(await http.GetAsync("/api/bilhetes?status=Cashout"));
        lista.EnumerateArray().Should().ContainSingle().Which.GetProperty("valorPago").GetDecimal().Should().Be(valor);

        // Repetir: ja encerrada, nada de credito novo; e a cotacao sai indisponivel.
        var repetido = await http.PostAsJsonAsync($"/api/bilhetes/{bilhete}/cashout", new { valor });
        repetido.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ApiFixture.LerAsync(repetido)).GetProperty("motivo").GetString().Should().Be("aposta já encerrada");
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(80m + valor);
        (await ApiFixture.LerAsync(await http.GetAsync($"/api/bilhetes/{bilhete}/cashout"))).GetProperty("disponivel").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Valor_diferente_do_atual_e_recusado_com_valor_mudou_e_a_cotacao_nova()
    {
        var (cliente, bilhete) = await ApostaAbertaAsync();
        var http = _api.Http(cliente.Token);
        var valor = (await ApiFixture.LerAsync(await http.GetAsync($"/api/bilhetes/{bilhete}/cashout"))).GetProperty("valor").GetDecimal();

        var r = await http.PostAsJsonAsync($"/api/bilhetes/{bilhete}/cashout", new { valor = valor + 0.50m });

        r.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var j = await ApiFixture.LerAsync(r);
        j.GetProperty("motivo").GetString().Should().Be("valor mudou");
        j.GetProperty("novaCotacao").GetProperty("valor").GetDecimal().Should().Be(valor);
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(80m);
    }

    [Fact]
    public async Task So_o_dono_logado_faz_cashout()
    {
        var (_, bilhete) = await ApostaAbertaAsync();
        var outro = await _api.NovoClienteAsync();

        (await _api.Http(outro.Token).GetAsync($"/api/bilhetes/{bilhete}/cashout")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _api.Http(outro.Token).PostAsJsonAsync($"/api/bilhetes/{bilhete}/cashout", new { valor = 1m }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _api.Http(_api.TokenGerente).GetAsync($"/api/bilhetes/{bilhete}/cashout")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _api.Http().GetAsync($"/api/bilhetes/{bilhete}/cashout")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
