using System.Net;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// Rota de diagnostico do odds-api.io: so gestao; sem Feed:Fonte=oddsapiio/chave (a API de teste roda no
// simulado) responde 404 e nao chama nada.
[Collection(ColecaoApi.Nome)]
public sealed class OddsApiIoHttpTests
{
    private const string Rota = "/api/backoffice/oddsapiio/diagnostico";
    private readonly ApiFixture _api;

    public OddsApiIoHttpTests(ApiFixture api) => _api = api;

    [Fact]
    public async Task Diagnostico_exige_gestao_e_sem_chave_responde_404()
    {
        (await _api.Http().GetAsync(Rota)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var cliente = await _api.NovoClienteAsync();
        (await _api.Http(cliente.Token).GetAsync(Rota)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await _api.Http(_api.TokenGerente).GetAsync(Rota)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _api.Http(_api.TokenAdmin).GetAsync(Rota)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
