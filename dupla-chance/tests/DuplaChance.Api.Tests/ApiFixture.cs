using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DuplaChance.Identidade;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DuplaChance.Api.Tests;

/// <summary>Todos os testes de integracao dividem UMA API em memoria (e um login do admin).</summary>
[CollectionDefinition(Nome)]
public sealed class ColecaoApi : ICollectionFixture<ApiFixture>
{
    public const string Nome = "api";
}

/// <summary>Cliente de teste cadastrado: token, ids e e-mail.</summary>
public sealed record ClienteTeste(string Token, Guid ClienteId, Guid UsuarioId, string Email);

/// <summary>
/// Sobe a API em memoria (Development: banco InMemory, admin com 2FA e gerente semeados, rotas de
/// dev mapeadas) e guarda os tokens do gerente e do admin. Cada teste cadastra os proprios clientes
/// (e-mail e CPF novos), entao os dados de um teste nao interferem nos outros.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    // Segredo TOTP fixo do admin semeado em Development (appsettings.Development.json).
    public const string SegredoAdminDev = "JBSWY3DPEHPK3PXP";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly WebApplicationFactory<Program> _fabrica;

    public ApiFixture()
    {
        // Sem Redis nos testes: valor em branco desliga a checagem de saude dele (Program a pula),
        // senao /health esperaria o timeout do Redis. Lido antes do host subir, por isso variavel de ambiente.
        Environment.SetEnvironmentVariable("ConnectionStrings__Redis", " ");
        _fabrica = CriarFabrica(limiteLoginPorIp: 100_000);
    }

    /// <summary>
    /// Fabrica da API em Development. O rate limit do login por IP e FOLGADO por padrao: a suite inteira
    /// loga muitas vezes do mesmo "IP" (o TestServer nao tem IP remoto). O teste do rate limit pede um
    /// limite baixo.
    /// </summary>
    public static WebApplicationFactory<Program> CriarFabrica(int limiteLoginPorIp, int janelaSegundos = 60)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LimiteLogin:Requisicoes"] = limiteLoginPorIp.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["LimiteLogin:JanelaSegundos"] = janelaSegundos.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }));
        });

    public string TokenGerente { get; private set; } = "";
    public string TokenAdmin { get; private set; } = "";

    public async Task InitializeAsync()
    {
        TokenGerente = await EntrarAsync("gerente@duplachance.dev", "Gerente@dev123");
        TokenAdmin = await EntrarAdminAsync();
    }

    public Task DisposeAsync()
    {
        _fabrica.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>HttpClient sem token, ou com o token dado.</summary>
    public HttpClient Http(string? token = null)
    {
        var http = _fabrica.CreateClient();
        if (token is not null)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    public async Task<string> EntrarAsync(string login, string senha, string? codigo = null)
    {
        var r = await Http().PostAsJsonAsync("/api/identidade/login", new { login, senha, codigo });
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        return (await LerAsync(r)).GetProperty("token").GetString()!;
    }

    /// <summary>
    /// Admin tem 2FA: o TOTP e calculado aqui a partir do segredo fixo de dev. O mesmo codigo nao
    /// vale duas vezes; se o do passo atual ja tiver sido usado, tenta o do proximo passo (a API
    /// aceita 1 passo de folga).
    /// </summary>
    private async Task<string> EntrarAdminAsync()
    {
        foreach (var deslocamento in new[] { 0, 30 })
        {
            var codigo = CodigoTotp.Gerar(SegredoAdminDev, DateTimeOffset.UtcNow.AddSeconds(deslocamento));
            var r = await Http().PostAsJsonAsync("/api/identidade/login",
                new { login = "admin@duplachance.dev", senha = "Admin@dev123", codigo });
            if (r.StatusCode == HttpStatusCode.OK)
                return (await LerAsync(r)).GetProperty("token").GetString()!;
        }
        throw new InvalidOperationException("Nao foi possivel logar o admin com o TOTP de dev.");
    }

    /// <summary>Cadastra um cliente novo (e-mail e CPF unicos) e faz o login dele.</summary>
    public async Task<ClienteTeste> NovoClienteAsync()
    {
        var email = $"cliente-{Guid.NewGuid():N}@teste.dev";
        var cadastro = await Http().PostAsJsonAsync("/api/identidade/cadastro", new
        {
            login = email,
            senha = "senha-forte-123",
            nome = "Cliente de Teste",
            cpf = CpfAleatorio(),
            dataNascimento = "1990-01-01",
            chavePix = email,
            aceiteRegulamento = true,
        });
        cadastro.StatusCode.Should().Be(HttpStatusCode.Created, await cadastro.Content.ReadAsStringAsync());
        var criado = await LerAsync(cadastro);

        return new ClienteTeste(
            await EntrarAsync(email, "senha-forte-123"),
            criado.GetProperty("clientId").GetGuid(),
            criado.GetProperty("usuarioId").GetGuid(),
            email);
    }

    public async Task CreditarAsync(Guid clienteId, decimal valor)
    {
        var r = await Http(TokenGerente).PostAsJsonAsync("/api/carteira/creditos", new { clienteId, valor });
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
    }

    public async Task<decimal> SaldoAsync(Guid clienteId)
    {
        var r = await Http(TokenGerente).GetAsync($"/api/carteira/{clienteId}/saldo");
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await LerAsync(r)).GetProperty("saldo").GetDecimal();
    }

    /// <summary>Corpo de aposta simples na primeira selecao aberta do book (odd e versao vigentes).</summary>
    public async Task<object> CorpoApostaAsync(Guid clienteIdNoCorpo, decimal valor)
    {
        var r = await Http(TokenGerente).GetAsync("/api/ingestao/precos");
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var jogo in (await LerAsync(r)).EnumerateArray())
            foreach (var mercado in jogo.GetProperty("mercados").EnumerateArray())
            {
                if (!mercado.GetProperty("aberto").GetBoolean())
                    continue;
                foreach (var s in mercado.GetProperty("selecoes").EnumerateArray())
                {
                    if (s.GetProperty("estado").GetString() != "Open" || s.GetProperty("odd").ValueKind == JsonValueKind.Null)
                        continue;
                    return new
                    {
                        requestId = Guid.NewGuid().ToString("N"),
                        clienteId = clienteIdNoCorpo,
                        tipo = "Simples",
                        valor,
                        selecoes = new[]
                        {
                            new
                            {
                                evento = jogo.GetProperty("jogo").GetString(),
                                mercado = mercado.GetProperty("mercado").GetString(),
                                selecao = s.GetProperty("selecao").GetString(),
                                odd = s.GetProperty("odd").GetDecimal(),
                                versao = s.GetProperty("versao").GetInt64(),
                            },
                        },
                    };
                }
            }
        throw new InvalidOperationException("Nenhuma selecao aberta no book.");
    }

    /// <summary>Aposta aceita do cliente; devolve o id do bilhete e a selecao apostada.</summary>
    public async Task<(Guid BilheteId, string Selecao)> ApostarAsync(ClienteTeste cliente, decimal valor)
    {
        var corpo = await CorpoApostaAsync(cliente.ClienteId, valor);
        var r = await Http(cliente.Token).PostAsJsonAsync("/api/apostas", corpo);
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        var selecao = JsonSerializer.SerializeToElement(corpo, Json).GetProperty("selecoes")[0].GetProperty("selecao").GetString()!;
        return ((await LerAsync(r)).GetProperty("bilheteId").GetGuid(), selecao);
    }

    public static async Task<JsonElement> LerAsync(HttpResponseMessage r)
        => JsonSerializer.Deserialize<JsonElement>(await r.Content.ReadAsStringAsync(), Json);

    /// <summary>CPF valido aleatorio (digitos verificadores calculados).</summary>
    public static string CpfAleatorio()
    {
        var d = new int[11];
        do
        {
            for (var i = 0; i < 9; i++) d[i] = Random.Shared.Next(10);
        } while (d.Take(9).Distinct().Count() == 1);
        d[9] = Verificador(d, 9);
        d[10] = Verificador(d, 10);
        return string.Concat(d);

        static int Verificador(int[] d, int n)
        {
            var soma = 0;
            for (var i = 0; i < n; i++) soma += d[i] * (n + 1 - i);
            var resto = soma % 11;
            return resto < 2 ? 0 : 11 - resto;
        }
    }
}
