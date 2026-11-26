using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// Rate limit do login por IP: uma API propria com limite baixo (3 por janela de 60 s). Na mesma
// colecao da suite (roda em serie): duas APIs subindo em paralelo dividiriam o banco InMemory do processo.
[Collection(ColecaoApi.Nome)]
public sealed class LimiteLoginHttpTests
{
    private const int Limite = 3;

    [Fact]
    public async Task Abaixo_do_limite_passa_e_acima_responde_429()
    {
        using var fabrica = ApiFixture.CriarFabrica(limiteLoginPorIp: Limite);
        var http = fabrica.CreateClient();
        var corpo = new { login = "gerente@duplachance.dev", senha = "Gerente@dev123" };

        for (var i = 1; i <= Limite; i++)
            (await http.PostAsJsonAsync("/api/identidade/login", corpo)).StatusCode.Should().Be(HttpStatusCode.OK, $"tentativa {i}");

        var excedeu = await http.PostAsJsonAsync("/api/identidade/login", corpo);

        excedeu.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        var erro = await ApiFixture.LerAsync(excedeu);
        erro.GetProperty("codigo").GetString().Should().Be("MuitasTentativasLogin");
        erro.GetProperty("motivo").GetString().Should().StartWith("muitas tentativas de login deste endereço");
        excedeu.Headers.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task Senha_errada_tambem_conta_e_o_limite_vale_so_para_o_login()
    {
        using var fabrica = ApiFixture.CriarFabrica(limiteLoginPorIp: Limite);
        var http = fabrica.CreateClient();

        for (var i = 0; i < Limite; i++)
            (await http.PostAsJsonAsync("/api/identidade/login", new { login = "x@teste.dev", senha = "errada123" }))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await http.PostAsJsonAsync("/api/identidade/login", new { login = "gerente@duplachance.dev", senha = "Gerente@dev123" }))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        // Outros endpoints nao entram no limite do login.
        (await http.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
