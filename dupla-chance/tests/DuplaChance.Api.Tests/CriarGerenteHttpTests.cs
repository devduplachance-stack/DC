using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// Admin cria conta de Gerente: POST /api/identidade/usuarios/gerente (so Admin) e GET /usuarios/gerentes.
[Collection(ColecaoApi.Nome)]
public sealed class CriarGerenteHttpTests
{
    private const string Rota = "/api/identidade/usuarios/gerente";
    private readonly ApiFixture _api;

    public CriarGerenteHttpTests(ApiFixture api) => _api = api;

    private static string Email() => $"gerente-{Guid.NewGuid():N}@teste.dev";

    [Fact]
    public async Task Admin_cria_gerente_que_loga_como_Gestao_e_aparece_na_lista()
    {
        var email = Email();

        var r = await _api.Http(_api.TokenAdmin).PostAsJsonAsync(Rota, new { email = email.ToUpperInvariant(), senha = "senha-temporaria-1" });

        r.StatusCode.Should().Be(HttpStatusCode.Created, await r.Content.ReadAsStringAsync());
        var criado = await ApiFixture.LerAsync(r);
        criado.GetProperty("perfil").GetString().Should().Be("Gerente");
        criado.GetProperty("login").GetString().Should().Be(email, "login normalizado (minusculo)");
        (await r.Content.ReadAsStringAsync()).Should().NotContain("senha-temporaria-1");

        // Loga como Gerente e acessa rota de Gestao.
        var token = await _api.EntrarAsync(email, "senha-temporaria-1");
        (await _api.Http(token).GetAsync("/api/identidade/clientes")).StatusCode.Should().Be(HttpStatusCode.OK);

        var lista = await ApiFixture.LerAsync(await _api.Http(_api.TokenAdmin).GetAsync("/api/identidade/usuarios/gerentes"));
        lista.EnumerateArray().Select(g => g.GetProperty("email").GetString()).Should().Contain(email).And.Contain("gerente@duplachance.dev");
        lista.ToString().Should().NotContain("senha").And.NotContain("hash");
    }

    [Fact]
    public async Task Gerente_comum_e_cliente_recebem_403_e_sem_token_401()
    {
        var corpo = new { email = Email(), senha = "senha-temporaria-1" };
        var cliente = await _api.NovoClienteAsync();

        (await _api.Http(_api.TokenGerente).PostAsJsonAsync(Rota, corpo)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _api.Http(cliente.Token).PostAsJsonAsync(Rota, corpo)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _api.Http().PostAsJsonAsync(Rota, corpo)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _api.Http(_api.TokenGerente).GetAsync("/api/identidade/usuarios/gerentes")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // E a conta nao foi criada por nenhuma dessas tentativas.
        var login = await _api.Http().PostAsJsonAsync("/api/identidade/login", new { login = corpo.email, senha = corpo.senha });
        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Email_duplicado_e_recusado_com_409_inclusive_de_cliente()
    {
        var email = Email();
        var admin = _api.Http(_api.TokenAdmin);
        (await admin.PostAsJsonAsync(Rota, new { email, senha = "senha-temporaria-1" })).StatusCode.Should().Be(HttpStatusCode.Created);

        var dup = await admin.PostAsJsonAsync(Rota, new { email = $"  {email.ToUpperInvariant()} ", senha = "outra-senha-123" });
        dup.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ApiFixture.LerAsync(dup)).GetProperty("codigo").GetString().Should().Be("LoginEmUso");

        var cliente = await _api.NovoClienteAsync();
        (await admin.PostAsJsonAsync(Rota, new { email = cliente.Email, senha = "senha-temporaria-1" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("nao-e-email", "senha-temporaria-1")]
    [InlineData("ok@teste.dev", "curta")]
    [InlineData("", "senha-temporaria-1")]
    public async Task Dados_invalidos_sao_400(string email, string senha)
        => (await _api.Http(_api.TokenAdmin).PostAsJsonAsync(Rota, new { email, senha })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
}
