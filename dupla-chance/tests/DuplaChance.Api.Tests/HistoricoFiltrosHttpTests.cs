using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// GET /api/bilhetes com filtros: status (ja existia) e periodo pela data da aposta (de/ate, [de, ate)).
[Collection(ColecaoApi.Nome)]
public sealed class HistoricoFiltrosHttpTests
{
    private readonly ApiFixture _api;

    public HistoricoFiltrosHttpTests(ApiFixture api) => _api = api;

    private static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("O"));

    private async Task<List<Guid>> IdsAsync(ClienteTeste cliente, string filtros)
    {
        var r = await _api.Http(cliente.Token).GetAsync($"/api/bilhetes?{filtros}");
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        return (await ApiFixture.LerAsync(r)).EnumerateArray().Select(b => b.GetProperty("id").GetGuid()).ToList();
    }

    [Fact]
    public async Task Filtro_por_status_e_por_periodo_devolve_o_subconjunto_certo()
    {
        var cliente = await _api.NovoClienteAsync();
        await _api.CreditarAsync(cliente.ClienteId, 200m);

        var (antigo, selecaoAntigo) = await _api.ApostarAsync(cliente, 10m);
        await Task.Delay(30);
        var marco = DateTimeOffset.UtcNow;
        await Task.Delay(30);
        var (novo, _) = await _api.ApostarAsync(cliente, 20m);

        var liquidar = await _api.Http(_api.TokenGerente).PostAsJsonAsync($"/api/bilhetes/{antigo}/liquidar",
            new { resultados = new Dictionary<string, string> { [selecaoAntigo] = "Lost" } });
        liquidar.StatusCode.Should().Be(HttpStatusCode.OK, await liquidar.Content.ReadAsStringAsync());

        (await IdsAsync(cliente, "")).Should().BeEquivalentTo([antigo, novo]);
        (await IdsAsync(cliente, "status=Perdido")).Should().Equal(antigo);
        (await IdsAsync(cliente, "status=aberto")).Should().Equal(novo);
        (await IdsAsync(cliente, "status=Ganho")).Should().BeEmpty();

        (await IdsAsync(cliente, $"de={Iso(marco)}")).Should().Equal(novo);
        (await IdsAsync(cliente, $"ate={Iso(marco)}")).Should().Equal(antigo);
        (await IdsAsync(cliente, $"de={Iso(marco.AddDays(-1))}&ate={Iso(marco.AddDays(1))}")).Should().BeEquivalentTo([antigo, novo]);
        (await IdsAsync(cliente, $"status=Perdido&de={Iso(marco)}")).Should().BeEmpty("os dois filtros valem juntos");
    }

    [Fact]
    public async Task Periodo_invertido_e_400_e_status_invalido_tambem()
    {
        var cliente = await _api.NovoClienteAsync();
        var http = _api.Http(cliente.Token);
        var agora = DateTimeOffset.UtcNow;

        (await http.GetAsync($"/api/bilhetes?de={Iso(agora)}&ate={Iso(agora.AddHours(-1))}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await http.GetAsync("/api/bilhetes?status=Cancelado")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
