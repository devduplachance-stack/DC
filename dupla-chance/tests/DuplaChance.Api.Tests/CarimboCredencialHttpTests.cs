using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// Redefinir a senha pelo e-mail derruba as sessoes abertas da conta (carimbo "cv" no JWT): o token
// emitido antes do reset passa a responder 401, um login novo funciona e a sessao de outro cliente segue.
[Collection(ColecaoApi.Nome)]
public sealed class CarimboCredencialHttpTests(ApiFixture api)
{
    private static string TokenDoLink(string texto)
    {
        var inicio = texto.IndexOf("token=", StringComparison.Ordinal) + "token=".Length;
        var fim = inicio;
        while (fim < texto.Length && !char.IsWhiteSpace(texto[fim])) fim++;
        return Uri.UnescapeDataString(texto[inicio..fim]);
    }

    private Task<HttpResponseMessage> ContaAsync(string token, Guid clienteId) =>
        api.Http(token).GetAsync($"/api/carteira/{clienteId}/conta");

    [Fact]
    public async Task Reset_de_senha_invalida_o_token_antigo_e_preserva_sessao_de_outro_cliente()
    {
        var cliente = await api.NovoClienteAsync();
        var outro = await api.NovoClienteAsync();
        (await ContaAsync(cliente.Token, cliente.ClienteId)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ContaAsync(outro.Token, outro.ClienteId)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await api.Http().PostAsJsonAsync("/api/identidade/esqueci-senha", new { email = cliente.Email }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var email = await api.Emails.AguardarAsync(cliente.Email);
        email.Should().NotBeNull();
        var troca = await api.Http().PostAsJsonAsync("/api/identidade/redefinir-senha",
            new { token = TokenDoLink(email!.Texto), novaSenha = "senha-nova-456" });
        troca.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ContaAsync(cliente.Token, cliente.ClienteId)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "o token emitido antes do reset foi revogado");

        var login = await api.Http().PostAsJsonAsync("/api/identidade/login", new { login = cliente.Email, senha = "senha-nova-456" });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var novoToken = (await ApiFixture.LerAsync(login)).GetProperty("token").GetString()!;
        (await ContaAsync(novoToken, cliente.ClienteId)).StatusCode
            .Should().Be(HttpStatusCode.OK, "o token pos-login carrega o carimbo novo");

        (await ContaAsync(outro.Token, outro.ClienteId)).StatusCode
            .Should().Be(HttpStatusCode.OK, "o reset de um cliente nao derruba a sessao de outro");
    }

    [Fact]
    public async Task Login_sem_reset_nao_revoga_tokens_anteriores()
    {
        var cliente = await api.NovoClienteAsync();
        (await api.Http().PostAsJsonAsync("/api/identidade/login", new { login = cliente.Email, senha = "senha-forte-123" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await ContaAsync(cliente.Token, cliente.ClienteId)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
