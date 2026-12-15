using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DuplaChance.Ingestao;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DuplaChance.Api.Tests;

/// <summary>
/// Realismo da liquidacao pela API: aposta anulada (volta a carteira, extrato "ApostaDevolvida"), linha de
/// quarto meio ganha (extrato "Premio"), bilhete legivel depois que o jogo sai do book e /precos sem
/// encerrados. Fim de jogo pela rota dev POST /api/ingestao/encerrar. Jogos ars-che e bot-flu: nenhum outro
/// teste aposta neles.
/// </summary>
[Collection(ColecaoApi.Nome)]
public sealed class RealismoLiquidacaoHttpTests
{
    private readonly ApiFixture _api;

    public RealismoLiquidacaoHttpTests(ApiFixture api) => _api = api;

    private async Task<JsonElement> PrecosAsync() => await ApiFixture.LerAsync(await _api.Http().GetAsync("/api/ingestao/precos"));

    private async Task<Guid> ApostarAsync(ClienteTeste cliente, string selecao, decimal valor)
    {
        var jogos = await PrecosAsync();
        var s = jogos.EnumerateArray().SelectMany(j => j.GetProperty("mercados").EnumerateArray())
            .SelectMany(m => m.GetProperty("selecoes").EnumerateArray())
            .Single(x => x.GetProperty("selecao").GetString() == selecao);
        var partes = selecao.Split(':');
        var r = await _api.Http(cliente.Token).PostAsJsonAsync("/api/apostas", new
        {
            requestId = Guid.NewGuid().ToString("N"),
            tipo = "Simples",
            valor,
            selecoes = new[]
            {
                new { evento = partes[0], mercado = $"{partes[0]}:{partes[1]}", selecao,
                      odd = s.GetProperty("odd").GetDecimal(), versao = s.GetProperty("versao").GetInt64() },
            },
        });
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        return (await ApiFixture.LerAsync(r)).GetProperty("bilheteId").GetGuid();
    }

    private async Task EncerrarAsync(object corpo)
    {
        var r = await _api.Http(_api.TokenGerente).PostAsJsonAsync("/api/ingestao/encerrar", corpo);
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> EsperarLiquidadoAsync(ClienteTeste cliente, Guid bilheteId)
    {
        for (var i = 0; i < 100; i++)
        {
            var bilhetes = await ApiFixture.LerAsync(await _api.Http(cliente.Token).GetAsync("/api/bilhetes"));
            var b = bilhetes.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == bilheteId);
            if (b.GetProperty("status").GetString() != "Aberto")
                return b;
            await Task.Delay(50);
        }
        throw new TimeoutException("bilhete nao liquidou");
    }

    private async Task<JsonElement> ExtratoAsync(ClienteTeste cliente)
    {
        var r = await _api.Http(cliente.Token).GetAsync($"/api/carteira/{cliente.ClienteId}/extrato");
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ApiFixture.LerAsync(r);
    }

    [Fact]
    public async Task Jogo_cancelado_devolve_a_aposta_e_o_extrato_mostra_aposta_devolvida()
    {
        var cliente = await _api.NovoClienteAsync();
        await _api.CreditarAsync(cliente.ClienteId, 500m);
        var id = await ApostarAsync(cliente, "ars-che:1x2:casa", 100m);
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(400m);

        await EncerrarAsync(new { jogo = "ars-che", placarCasa = 0, placarFora = 0, status = "Cancelado" });

        var b = await EsperarLiquidadoAsync(cliente, id);
        b.GetProperty("status").GetString().Should().Be("Devolvido");
        b.GetProperty("valorPago").GetDecimal().Should().Be(100m);
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(500m);

        // Bilhete autossuficiente: o jogo saiu do book, os nomes ficaram no bilhete.
        (await PrecosAsync()).EnumerateArray().Should().NotContain(j => j.GetProperty("jogo").GetString() == "ars-che");
        var s = b.GetProperty("selecoes")[0];
        s.GetProperty("mandante").GetString().Should().Be("Arsenal");
        s.GetProperty("visitante").GetString().Should().Be("Chelsea");
        s.GetProperty("nomeMercado").GetString().Should().NotBeNullOrWhiteSpace();
        s.GetProperty("rotuloSelecao").GetString().Should().NotBeNullOrWhiteSpace();
        s.GetProperty("competicao").GetString().Should().NotBeNullOrWhiteSpace();

        var extrato = await ExtratoAsync(cliente);
        extrato[0].GetProperty("tipo").GetString().Should().Be("ApostaDevolvida"); // mais recente primeiro
        extrato[0].GetProperty("valor").GetDecimal().Should().Be(100m);
        extrato[0].GetProperty("bilheteId").GetGuid().Should().Be(id);
        extrato[1].GetProperty("tipo").GetString().Should().Be("Aposta");
        extrato[1].GetProperty("valor").GetDecimal().Should().Be(-100m);
    }

    [Fact]
    public async Task Linha_de_quarto_meio_ganha_paga_a_metade_e_o_extrato_mostra_premio()
    {
        // Handicap -0.75 em bot-flu (o simulador ao vivo cria; aqui o feed ao vivo esta desligado).
        var book = _api.Servicos.GetRequiredService<PriceBook>();
        var agora = DateTimeOffset.UtcNow;
        var mercado = new Market(new MarketId("bot-flu:handicap_-0.75"), new FixtureId("bot-flu"), "handicap_-0.75", "Handicap asiático", PriceState.Open);
        var casa = new SelectionId("bot-flu:handicap_-0.75:casa");
        book.Atualizar(new LoteOdds([], [mercado], [new Selection(casa, mercado.Id, "Botafogo -0.75")],
            [new Price(casa, 2.10m, PriceState.Open, 1, agora)]), agora);

        var cliente = await _api.NovoClienteAsync();
        await _api.CreditarAsync(cliente.ClienteId, 500m);
        var id = await ApostarAsync(cliente, casa.Value, 100m);
        var oddTravada = (await ApiFixture.LerAsync(await _api.Http(cliente.Token).GetAsync("/api/bilhetes")))
            .EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id).GetProperty("oddTotal").GetDecimal();

        await EncerrarAsync(new { jogo = "bot-flu", placarCasa = 1, placarFora = 0 });

        // -0.5 ganha, -1.0 devolve: 100 x (odd + 1) / 2
        var esperado = Math.Round(100m * (oddTravada + 1m) / 2m, 2, MidpointRounding.AwayFromZero);
        var b = await EsperarLiquidadoAsync(cliente, id);
        b.GetProperty("status").GetString().Should().Be("Ganho");
        b.GetProperty("valorPago").GetDecimal().Should().Be(esperado);
        var s = b.GetProperty("selecoes")[0];
        s.GetProperty("resultado").GetString().Should().Be("HalfWon");
        s.GetProperty("linha").GetDecimal().Should().Be(-0.75m);
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(400m + esperado);

        var extrato = await ExtratoAsync(cliente);
        extrato[0].GetProperty("tipo").GetString().Should().Be("Premio"); // retorno > stake
        extrato[0].GetProperty("valor").GetDecimal().Should().Be(esperado);
    }

    [Fact]
    public async Task Extrato_so_do_proprio_cliente_e_encerrar_exige_gestao()
    {
        var a = await _api.NovoClienteAsync();
        var b = await _api.NovoClienteAsync();
        (await _api.Http(a.Token).GetAsync($"/api/carteira/{b.ClienteId}/extrato")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _api.Http(_api.TokenGerente).GetAsync($"/api/carteira/{a.ClienteId}/extrato")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _api.Http(a.Token).PostAsJsonAsync("/api/ingestao/encerrar", new { jogo = "for-cea", placarCasa = 0, placarFora = 0 }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _api.Http(_api.TokenGerente).PostAsJsonAsync("/api/ingestao/encerrar", new { jogo = "for-cea", placarCasa = 0, placarFora = 0, status = "Talvez" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
