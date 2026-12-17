using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// Esqueci minha senha de ponta a ponta: resposta igual com e sem conta, link do e-mail troca a senha uma vez,
// erros estruturados para token invalido/expirado e o 429 por IP.
[Collection(ColecaoApi.Nome)]
public sealed class RedefinicaoSenhaHttpTests(ApiFixture api)
{
    private const string MensagemEsperada =
        "Se o e-mail estiver cadastrado, enviamos um link para redefinir a senha. Confira também a caixa de spam.";

    private static string TokenDoLink(string texto)
    {
        var inicio = texto.IndexOf("token=", StringComparison.Ordinal) + "token=".Length;
        var fim = inicio;
        while (fim < texto.Length && !char.IsWhiteSpace(texto[fim])) fim++;
        return Uri.UnescapeDataString(texto[inicio..fim]);
    }

    [Fact]
    public async Task Esqueci_senha_responde_200_igual_para_email_desconhecido_e_nao_envia_nada()
    {
        var email = $"ninguem-{Guid.NewGuid():N}@teste.dev";

        var r = await api.Http().PostAsJsonAsync("/api/identidade/esqueci-senha", new { email });

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApiFixture.LerAsync(r)).GetProperty("mensagem").GetString().Should().Be(MensagemEsperada);
        (await api.Emails.AguardarAsync(email, TimeSpan.FromMilliseconds(300))).Should().BeNull();
    }

    [Fact]
    public async Task Fluxo_completo_troca_a_senha_e_o_link_nao_vale_de_novo()
    {
        var cliente = await api.NovoClienteAsync();

        var pedido = await api.Http().PostAsJsonAsync("/api/identidade/esqueci-senha", new { email = cliente.Email.ToUpperInvariant() });
        pedido.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApiFixture.LerAsync(pedido)).GetProperty("mensagem").GetString().Should().Be(MensagemEsperada,
            "a resposta e a mesma de um e-mail sem conta");

        var email = await api.Emails.AguardarAsync(cliente.Email);
        email.Should().NotBeNull();
        email!.Texto.Should().Contain("https://front.teste/redefinir-senha?token=");
        var token = TokenDoLink(email.Texto);

        var troca = await api.Http().PostAsJsonAsync("/api/identidade/redefinir-senha", new { token, novaSenha = "senha-nova-456" });
        troca.StatusCode.Should().Be(HttpStatusCode.NoContent, await troca.Content.ReadAsStringAsync());

        (await api.Http().PostAsJsonAsync("/api/identidade/login", new { login = cliente.Email, senha = "senha-nova-456" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await api.Http().PostAsJsonAsync("/api/identidade/login", new { login = cliente.Email, senha = "senha-forte-123" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var deNovo = await api.Http().PostAsJsonAsync("/api/identidade/redefinir-senha", new { token, novaSenha = "outra-senha-789" });
        deNovo.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var erro = await ApiFixture.LerAsync(deNovo);
        erro.GetProperty("codigo").GetString().Should().Be("TokenInvalido");
        erro.GetProperty("campo").GetString().Should().Be("token");
        erro.GetProperty("motivo").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Token_desconhecido_responde_400_TokenInvalido()
    {
        var r = await api.Http().PostAsJsonAsync("/api/identidade/redefinir-senha", new { token = "nao-existe", novaSenha = "senha-nova-456" });

        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var erro = await ApiFixture.LerAsync(r);
        erro.GetProperty("codigo").GetString().Should().Be("TokenInvalido");
        erro.GetProperty("motivo").GetString().Should().Be("Este link de redefinição não é válido ou já foi usado. Peça um novo.");
        erro.GetProperty("campo").GetString().Should().Be("token");
    }

    [Fact]
    public async Task Senha_nova_curta_responde_400_no_campo_novaSenha()
    {
        var r = await api.Http().PostAsJsonAsync("/api/identidade/redefinir-senha", new { token = "qualquer", novaSenha = "curta" });

        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var erro = await ApiFixture.LerAsync(r);
        erro.GetProperty("codigo").GetString().Should().Be("DadosInvalidos");
        erro.GetProperty("campo").GetString().Should().Be("novaSenha");
    }

    [Fact]
    public async Task Esqueci_senha_acima_do_limite_por_IP_responde_429()
    {
        using var fabrica = ApiFixture.CriarFabrica(limiteLoginPorIp: 100_000, limiteEsqueciSenha: 2);
        var http = fabrica.CreateClient();

        for (var i = 1; i <= 2; i++)
            (await http.PostAsJsonAsync("/api/identidade/esqueci-senha", new { email = $"x{i}@teste.dev" }))
                .StatusCode.Should().Be(HttpStatusCode.OK, $"pedido {i}");

        var excedeu = await http.PostAsJsonAsync("/api/identidade/esqueci-senha", new { email = "x3@teste.dev" });

        excedeu.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        excedeu.Headers.RetryAfter.Should().NotBeNull();
        var erro = await ApiFixture.LerAsync(excedeu);
        erro.GetProperty("codigo").GetString().Should().Be("MuitasTentativas");
        erro.GetProperty("motivo").GetString().Should().StartWith("Muitos pedidos de redefinição");
        // O limite e so do esqueci-senha: o login segue livre.
        (await http.PostAsJsonAsync("/api/identidade/login", new { login = "gerente@duplachance.dev", senha = "Gerente@dev123" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
