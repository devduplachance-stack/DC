using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace DuplaChance.Api.Tests;

// A API em PRODUCTION: o que o produto usa existe (protegido por perfil); o que e de dev ou vira job
// nao existe (404). Banco InMemory e chave JWT de teste via config. Sem semente de usuarios fora de
// dev, o token de gerente e assinado aqui com a mesma chave. Na colecao da suite (roda em serie).
[Collection(ColecaoApi.Nome)]
public sealed class RotasProducaoHttpTests : IDisposable
{
    private const string ChaveJwtTeste = "chave-jwt-de-teste-de-producao-com-32-bytes!!";
    private static readonly Guid Qualquer = Guid.Parse("11111111-2222-4333-8444-555555555555");

    private readonly WebApplicationFactory<Program> _fabrica;

    public RotasProducaoHttpTests()
    {
        Environment.SetEnvironmentVariable("ConnectionStrings__Redis", " ");
        _fabrica = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Banco:EmMemoria"] = "true",
                ["Jwt:Chave"] = ChaveJwtTeste,
                ["LimiteLogin:Requisicoes"] = "100000",
            }));
        });
    }

    public void Dispose() => _fabrica.Dispose();

    /// <summary>
    /// JWT de gerente com os parametros de producao (emissor/audiencia do appsettings.json). O gerente existe no banco:
    /// o carimbo de credencial recusa token de usuario inexistente.
    /// </summary>
    private string TokenGerente()
    {
        using var escopo = _fabrica.Services.CreateScope();
        var db = escopo.ServiceProvider.GetRequiredService<DuplaChance.Identidade.IdentidadeDbContext>();
        var gerente = new DuplaChance.Identidade.Usuario($"gerente-{Guid.NewGuid():N}@producao.teste", "x",
            DuplaChance.Identidade.Perfil.Gerente, DateTimeOffset.UtcNow);
        db.Usuarios.Add(gerente);
        db.SaveChanges();
        return AssinarGerente(gerente.Id);
    }

    private static string AssinarGerente(Guid usuarioId) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = "dupla-chance-api",
        Audience = "dupla-chance",
        Claims = new Dictionary<string, object>
        {
            ["sub"] = usuarioId.ToString(),
            ["perfil"] = "Gerente",
            ["email"] = "gerente@producao.teste",
        },
        Expires = DateTime.UtcNow.AddMinutes(10),
        SigningCredentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ChaveJwtTeste)), SecurityAlgorithms.HmacSha256),
    });

    private HttpClient Http(string? token = null)
    {
        var http = _fabrica.CreateClient();
        if (token is not null)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private static Task<HttpResponseMessage> Chamar(HttpClient http, string metodo, string rota)
        => metodo == "GET" ? http.GetAsync(rota) : http.PostAsJsonAsync(rota, new { });

    [Theory]
    [InlineData("GET", "/api/carteira/{id}/saldo")]
    [InlineData("GET", "/api/carteira/{id}/conta")]
    [InlineData("POST", "/api/carteira/creditos")]
    [InlineData("GET", "/api/bilhetes")]
    [InlineData("POST", "/api/bilhetes/{id}/liquidar")]
    public async Task Rotas_do_produto_existem_em_producao_e_exigem_token(string metodo, string rota)
    {
        var r = await Chamar(Http(), metodo, rota.Replace("{id}", Qualquer.ToString()));

        r.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{metodo} {rota} deve existir (401, nao 404)");
    }

    [Theory]
    [InlineData("GET", "/api/identidade/2fa/codigo-dev?login=admin@duplachance.dev")]
    [InlineData("POST", "/api/fechamento")]
    [InlineData("POST", "/api/fechamento/vencer-pendencias")]
    [InlineData("POST", "/api/ingestao/atualizar")]
    public async Task Rotas_de_dev_ou_de_job_nao_existem_em_producao(string metodo, string rota)
    {
        // Mesmo com token de gestao: a rota nem foi mapeada.
        var r = await Chamar(Http(TokenGerente()), metodo, rota);

        r.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{metodo} {rota}");
    }

    [Fact]
    public async Task Gerente_usa_credito_saldo_bilhetes_e_liquidacao_em_producao()
    {
        var gerente = Http(TokenGerente());
        var cliente = Guid.NewGuid();

        var credito = await gerente.PostAsJsonAsync("/api/carteira/creditos", new { clienteId = cliente, valor = 50m });
        credito.StatusCode.Should().Be(HttpStatusCode.OK, await credito.Content.ReadAsStringAsync());

        var saldo = await gerente.GetAsync($"/api/carteira/{cliente}/saldo");
        saldo.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApiFixture.LerAsync(saldo)).GetProperty("saldo").GetDecimal().Should().Be(50m);

        (await gerente.GetAsync($"/api/bilhetes?clienteId={cliente}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Liquidar um bilhete inexistente: 404 da regra (o endpoint existe e roda).
        var liquidar = await gerente.PostAsJsonAsync($"/api/bilhetes/{Qualquer}/liquidar",
            new { resultados = new Dictionary<string, string> { ["sel"] = "Won" } });
        liquidar.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Liquidacao_retroativa_so_em_dev()
    {
        var r = await Http(TokenGerente()).PostAsJsonAsync($"/api/bilhetes/{Qualquer}/liquidar", new
        {
            resultados = new Dictionary<string, string> { ["sel"] = "Won" },
            liquidadoEm = DateTimeOffset.UtcNow.AddDays(-3),
        });

        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ApiFixture.LerAsync(r)).GetProperty("motivo").GetString().Should().Be("'liquidadoEm' só é aceito em desenvolvimento");
    }
}
