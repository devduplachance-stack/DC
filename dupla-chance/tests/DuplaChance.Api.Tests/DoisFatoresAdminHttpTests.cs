using System.Net;
using System.Net.Http.Json;
using DuplaChance.Identidade;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// Endpoints de gestao do 2FA por HTTP: resetar e destravar so para Admin; desativar pelo proprio
// usuario; 2FA opcional (admin entra so com senha e pode ativar e desativar o proprio).
[Collection(ColecaoApi.Nome)]
public sealed class DoisFatoresAdminHttpTests
{
    private readonly ApiFixture _api;

    public DoisFatoresAdminHttpTests(ApiFixture api) => _api = api;

    /// <summary>O cliente ativa o 2FA pela API (iniciar + confirmar); devolve o segredo.</summary>
    private async Task<string> AtivarDoisFatoresAsync(ClienteTeste cliente)
    {
        var http = _api.Http(cliente.Token);
        var iniciar = await http.PostAsync("/api/identidade/2fa/iniciar", null);
        iniciar.StatusCode.Should().Be(HttpStatusCode.OK);
        var segredo = (await ApiFixture.LerAsync(iniciar)).GetProperty("segredo").GetString()!;

        var confirmar = await http.PostAsJsonAsync("/api/identidade/2fa/confirmar",
            new { codigo = CodigoTotp.Gerar(segredo, DateTimeOffset.UtcNow) });
        confirmar.StatusCode.Should().Be(HttpStatusCode.OK, await confirmar.Content.ReadAsStringAsync());
        return segredo;
    }

    private async Task<bool> DoisFatoresAtivoAsync(ClienteTeste cliente)
    {
        var r = await _api.Http(cliente.Token).GetAsync("/api/identidade/2fa/status");
        return (await ApiFixture.LerAsync(r)).GetProperty("ativo").GetBoolean();
    }

    [Theory]
    [InlineData("resetar-2fa")]
    [InlineData("destravar-2fa")]
    public async Task Cliente_e_gerente_sao_barrados_nas_acoes_de_admin(string acao)
    {
        var cliente = await _api.NovoClienteAsync();
        var rota = $"/api/identidade/usuarios/{cliente.UsuarioId}/{acao}";

        (await _api.Http(cliente.Token).PostAsync(rota, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _api.Http(_api.TokenGerente).PostAsync(rota, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admin_reseta_o_2FA_de_um_cliente()
    {
        var cliente = await _api.NovoClienteAsync();
        await AtivarDoisFatoresAsync(cliente);
        (await DoisFatoresAtivoAsync(cliente)).Should().BeTrue();

        var r = await _api.Http(_api.TokenAdmin).PostAsync($"/api/identidade/usuarios/{cliente.UsuarioId}/resetar-2fa", null);

        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        (await DoisFatoresAtivoAsync(cliente)).Should().BeFalse();
        // Resetar de novo: o usuario ja nao tem 2FA.
        (await _api.Http(_api.TokenAdmin).PostAsync($"/api/identidade/usuarios/{cliente.UsuarioId}/resetar-2fa", null))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Admin_destrava_um_usuario()
    {
        var cliente = await _api.NovoClienteAsync();

        var r = await _api.Http(_api.TokenAdmin).PostAsync($"/api/identidade/usuarios/{cliente.UsuarioId}/destravar-2fa", null);

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApiFixture.LerAsync(r)).GetProperty("estavaBloqueado").GetBoolean().Should().BeFalse();
        (await _api.Http(_api.TokenAdmin).PostAsync($"/api/identidade/usuarios/{Guid.NewGuid()}/destravar-2fa", null))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Cliente_desativa_o_proprio_2FA_com_senha_e_codigo()
    {
        var cliente = await _api.NovoClienteAsync();
        var segredo = await AtivarDoisFatoresAsync(cliente);
        var http = _api.Http(cliente.Token);

        var senhaErrada = await http.PostAsJsonAsync("/api/identidade/2fa/desativar",
            new { senha = "errada", codigo = CodigoTotp.Gerar(segredo, DateTimeOffset.UtcNow.AddSeconds(30)) });
        senhaErrada.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await DoisFatoresAtivoAsync(cliente)).Should().BeTrue();

        // Proximo passo do TOTP: o do confirmar ja foi usado e nao vale de novo.
        var r = await http.PostAsJsonAsync("/api/identidade/2fa/desativar",
            new { senha = "senha-forte-123", codigo = CodigoTotp.Gerar(segredo, DateTimeOffset.UtcNow.AddSeconds(30)) });

        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        (await DoisFatoresAtivoAsync(cliente)).Should().BeFalse();
    }

    [Fact]
    public async Task Admin_entra_so_com_email_e_senha_como_o_gerente()
    {
        foreach (var (login, senha, perfil) in new[]
                 {
                     ("admin@duplachance.dev", "Admin@dev123", "Admin"),
                     ("gerente@duplachance.dev", "Gerente@dev123", "Gerente"),
                 })
        {
            var r = await _api.Http().PostAsJsonAsync("/api/identidade/login", new { login, senha });

            r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
            var corpo = await ApiFixture.LerAsync(r);
            corpo.GetProperty("perfil").GetString().Should().Be(perfil);
            corpo.GetProperty("token").GetString().Should().NotBeNullOrEmpty();
            // Nao ha mais aviso de 2FA obrigatorio no contrato do login.
            corpo.TryGetProperty("deveAtivar2fa", out _).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Admin_ativa_e_desativa_o_proprio_2FA_voluntariamente()
    {
        // Token proprio (o do fixture fica intocado). Ao fim o admin volta a ficar sem 2FA, como semeado.
        var token = await _api.EntrarAsync("admin@duplachance.dev", "Admin@dev123");
        var http = _api.Http(token);

        var iniciar = await http.PostAsync("/api/identidade/2fa/iniciar", null);
        iniciar.StatusCode.Should().Be(HttpStatusCode.OK);
        var segredo = (await ApiFixture.LerAsync(iniciar)).GetProperty("segredo").GetString()!;
        var confirmar = await http.PostAsJsonAsync("/api/identidade/2fa/confirmar",
            new { codigo = CodigoTotp.Gerar(segredo, DateTimeOffset.UtcNow) });
        try
        {
            confirmar.StatusCode.Should().Be(HttpStatusCode.OK, await confirmar.Content.ReadAsStringAsync());

            // Com o 2FA ativo, o login do admin passa a pedir o codigo.
            var semCodigo = await _api.Http().PostAsJsonAsync("/api/identidade/login",
                new { login = "admin@duplachance.dev", senha = "Admin@dev123" });
            semCodigo.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        finally
        {
            // Proximo passo do TOTP: o do confirmar ja foi usado e nao vale de novo.
            var desativar = await http.PostAsJsonAsync("/api/identidade/2fa/desativar",
                new { senha = "Admin@dev123", codigo = CodigoTotp.Gerar(segredo, DateTimeOffset.UtcNow.AddSeconds(30)) });
            desativar.StatusCode.Should().Be(HttpStatusCode.OK, await desativar.Content.ReadAsStringAsync());
        }

        var status = await http.GetAsync("/api/identidade/2fa/status");
        (await ApiFixture.LerAsync(status)).GetProperty("ativo").GetBoolean().Should().BeFalse();
        (await _api.Http().PostAsJsonAsync("/api/identidade/login",
            new { login = "admin@duplachance.dev", senha = "Admin@dev123" })).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Lista_de_clientes_traz_o_usuarioId_que_os_endpoints_de_admin_usam()
    {
        var cliente = await _api.NovoClienteAsync();

        var r = await _api.Http(_api.TokenGerente).GetAsync("/api/identidade/clientes");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = (await ApiFixture.LerAsync(r)).EnumerateArray()
            .Single(c => c.GetProperty("clientId").GetGuid() == cliente.ClienteId);
        item.GetProperty("usuarioId").GetGuid().Should().Be(cliente.UsuarioId);

        // E esse usuarioId e o que o admin usa para destravar.
        (await _api.Http(_api.TokenAdmin).PostAsync($"/api/identidade/usuarios/{item.GetProperty("usuarioId").GetGuid()}/destravar-2fa", null))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
