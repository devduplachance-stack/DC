using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// Jogo responsavel pela API: o cliente define autoexclusao/limites em /api/carteira/jogo-responsavel e o
// POST /api/apostas recusa (422, motivo claro). A expiracao (relogio) e testada no DuplaChance.Tests.
[Collection(ColecaoApi.Nome)]
public sealed class JogoResponsavelHttpTests
{
    private const string Rota = "/api/carteira/jogo-responsavel";
    private readonly ApiFixture _api;

    public JogoResponsavelHttpTests(ApiFixture api) => _api = api;

    private async Task<(ClienteTeste Cliente, HttpClient Http)> ClienteComSaldoAsync(decimal saldo = 500m)
    {
        var cliente = await _api.NovoClienteAsync();
        await _api.CreditarAsync(cliente.ClienteId, saldo);
        return (cliente, _api.Http(cliente.Token));
    }

    private async Task<HttpResponseMessage> ApostarAsync(ClienteTeste cliente, decimal valor)
        => await _api.Http(cliente.Token).PostAsJsonAsync("/api/apostas", await _api.CorpoApostaAsync(cliente.ClienteId, valor));

    [Fact]
    public async Task Sem_controles_o_estado_vem_vazio()
    {
        var (_, http) = await ClienteComSaldoAsync();

        var r = await http.GetAsync(Rota);

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var j = await ApiFixture.LerAsync(r);
        j.GetProperty("autoexcluido").GetBoolean().Should().BeFalse();
        j.GetProperty("limitePorAposta").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        j.GetProperty("perdaNoPeriodo").GetDecimal().Should().Be(0m);
        r.Headers.CacheControl!.NoStore.Should().BeTrue("dado do cliente: nunca na borda");
    }

    [Fact]
    public async Task Cliente_autoexcluido_e_recusado_com_mensagem_clara()
    {
        var (cliente, http) = await ClienteComSaldoAsync();

        var r = await http.PostAsJsonAsync($"{Rota}/autoexclusao", new { dias = 7 });

        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        var j = await ApiFixture.LerAsync(r);
        j.GetProperty("autoexcluido").GetBoolean().Should().BeTrue();
        j.GetProperty("autoexcluidoAte").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(7), TimeSpan.FromMinutes(1));

        var aposta = await ApostarAsync(cliente, 10m);
        aposta.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ApiFixture.LerAsync(aposta)).GetProperty("motivo").GetString().Should().StartWith("autoexclusão ativa até");
        (await _api.SaldoAsync(cliente.ClienteId)).Should().Be(500m);
    }

    [Fact]
    public async Task Aposta_acima_do_limite_e_recusada_e_dentro_do_limite_passa()
    {
        var (cliente, http) = await ClienteComSaldoAsync();
        (await http.PutAsJsonAsync($"{Rota}/limites", new { limitePorAposta = 20m, limitePerda = 50m, periodoPerdaDias = 1 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var acimaPorAposta = await ApostarAsync(cliente, 25m);
        acimaPorAposta.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ApiFixture.LerAsync(acimaPorAposta)).GetProperty("motivo").GetString().Should().Contain("limite por aposta (R$ 20,00)");

        (await ApostarAsync(cliente, 20m)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApostarAsync(cliente, 20m)).StatusCode.Should().Be(HttpStatusCode.OK);

        var acimaPerda = await ApostarAsync(cliente, 15m); // 40 em aberto + 15 > 50
        acimaPerda.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ApiFixture.LerAsync(acimaPerda)).GetProperty("motivo").GetString().Should().Contain("limite de perda de R$ 50,00 por dia");
        (await ApostarAsync(cliente, 10m)).StatusCode.Should().Be(HttpStatusCode.OK);

        var estado = await ApiFixture.LerAsync(await http.GetAsync(Rota));
        estado.GetProperty("perdaNoPeriodo").GetDecimal().Should().Be(50m);
        estado.GetProperty("disponivelNoPeriodo").GetDecimal().Should().Be(0m);
    }

    [Fact]
    public async Task Afrouxar_o_limite_fica_pendente_e_o_limite_atual_continua_valendo()
    {
        var (cliente, http) = await ClienteComSaldoAsync();
        await http.PutAsJsonAsync($"{Rota}/limites", new { limitePorAposta = 20m });

        var r = await http.PutAsJsonAsync($"{Rota}/limites", new { limitePorAposta = (decimal?)null });

        var j = await ApiFixture.LerAsync(r);
        j.GetProperty("limitePorAposta").GetDecimal().Should().Be(20m);
        j.GetProperty("pendente").GetProperty("removerLimitePorAposta").GetBoolean().Should().BeTrue();
        (await ApostarAsync(cliente, 30m)).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Theory]
    [InlineData("autoexclusao", "{\"dias\":2}")]
    [InlineData("limites", "{\"limitePorAposta\":-1}")]
    [InlineData("limites", "{\"limitePerda\":10,\"periodoPerdaDias\":3}")]
    public async Task Pedido_invalido_e_400(string acao, string json)
    {
        var (_, http) = await ClienteComSaldoAsync();
        var conteudo = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        var r = acao == "autoexclusao" ? await http.PostAsync($"{Rota}/{acao}", conteudo) : await http.PutAsync($"{Rota}/{acao}", conteudo);

        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task So_o_cliente_logado_usa_e_gestao_nao_tem_acesso()
    {
        (await _api.Http().GetAsync(Rota)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _api.Http(_api.TokenGerente).GetAsync(Rota)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
