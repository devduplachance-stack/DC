using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Api.Tests;

// Configuracao de PRODUCTION para o deploy (Railway): CORS so para as origens configuradas, /health sem
// Redis e migracoes no startup so com APLICAR_MIGRACOES.
//
// A config vai por VARIAVEL DE AMBIENTE, como no Railway: o Program.cs le CORS, banco e health checks
// ao montar os servicos, e nesse momento so enxerga o que o CreateBuilder carregou (appsettings + env);
// o ConfigureAppConfiguration do WebApplicationFactory chega depois. Na colecao da suite (roda em serie),
// e cada teste restaura as variaveis que mudou.
[Collection(ColecaoApi.Nome)]
public sealed class ProducaoConfigHttpTests
{
    private const string ChaveJwtTeste = "chave-jwt-de-teste-de-producao-com-32-bytes!!";

    /// <summary>API em Production com as envs dadas (alem de banco InMemory e chave JWT de teste).</summary>
    private sealed class Producao : IDisposable
    {
        private readonly Dictionary<string, string?> _anteriores = new();
        public WebApplicationFactory<Program> Fabrica { get; }

        public Producao(Dictionary<string, string?> envs)
        {
            var todas = new Dictionary<string, string?>
            {
                ["Banco__EmMemoria"] = "true",
                ["Jwt__Chave"] = ChaveJwtTeste,
                ["Frontend__Origens"] = null,
                ["APLICAR_MIGRACOES"] = null,
                ["ConnectionStrings__Postgres"] = null,
                // As outras classes poem " " no processo; aqui vale so o appsettings (ou o teste).
                ["ConnectionStrings__Redis"] = null,
                ["ProxyReverso__Habilitado"] = null,
                ["LimiteLogin__Requisicoes"] = null,
            };
            foreach (var (k, v) in envs) todas[k] = v;
            foreach (var (k, v) in todas)
            {
                _anteriores[k] = Environment.GetEnvironmentVariable(k);
                Environment.SetEnvironmentVariable(k, v);
            }
            Fabrica = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Production"));
        }

        public void Dispose()
        {
            Fabrica.Dispose();
            foreach (var (k, v) in _anteriores) Environment.SetEnvironmentVariable(k, v);
        }
    }

    private static async Task<string?> PreflightAsync(WebApplicationFactory<Program> fabrica, string origem)
    {
        var req = new HttpRequestMessage(HttpMethod.Options, "/api/ingestao/precos");
        req.Headers.Add("Origin", origem);
        req.Headers.Add("Access-Control-Request-Method", "GET");
        var r = await fabrica.CreateClient().SendAsync(req);
        return r.Headers.TryGetValues("Access-Control-Allow-Origin", out var v) ? v.Single() : null;
    }

    // --- CORS ---

    [Fact]
    public async Task Cors_libera_as_origens_de_Frontend_Origens_lista_por_virgula_e_sem_barra_final()
    {
        // Formato de env unica: Frontend__Origens=https://a,https://b/
        using var api = new Producao(new() { ["Frontend__Origens"] = "https://site.app, https://outro.app/" });
        var fabrica = api.Fabrica;

        (await PreflightAsync(fabrica, "https://site.app")).Should().Be("https://site.app");
        (await PreflightAsync(fabrica, "https://outro.app")).Should().Be("https://outro.app");
        (await PreflightAsync(fabrica, "https://intruso.app")).Should().BeNull();
    }

    [Fact]
    public async Task Cors_aceita_o_formato_de_array()
    {
        using var api = new Producao(new() { ["Frontend__Origens__0"] = "https://site.app" });
        var fabrica = api.Fabrica;

        (await PreflightAsync(fabrica, "https://site.app")).Should().Be("https://site.app");
    }

    [Fact]
    public async Task Cors_sem_origem_configurada_nao_libera_nada()
    {
        using var api = new Producao(new());

        (await PreflightAsync(api.Fabrica, "http://localhost:3000")).Should().BeNull();
    }

    [Fact]
    public async Task Cors_ignora_curinga()
    {
        using var api = new Producao(new() { ["Frontend__Origens"] = "*" });

        (await PreflightAsync(api.Fabrica, "https://qualquer.app")).Should().BeNull();
    }

    // --- /health ---

    [Fact]
    public async Task Health_em_producao_responde_sem_Redis()
    {
        // Nenhuma env de Redis: so o appsettings.json de producao, que nao tem ConnectionStrings:Redis.
        using var api = new Producao(new());

        var checks = api.Fabrica.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;
        checks.Select(c => c.Name).Should().NotContain("redis");
        var r = await api.Fabrica.CreateClient().GetAsync("/health");
        r.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Postgres_sem_connection_string_sobe_mas_health_fica_vermelho()
    {
        // Banco:EmMemoria=false sem ConnectionStrings:Postgres e sem APLICAR_MIGRACOES: nao migra nada.
        using var api = new Producao(new() { ["Banco__EmMemoria"] = "false" });

        var r = await api.Fabrica.CreateClient().GetAsync("/health");

        r.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    // --- migracoes ---

    [Fact]
    public void Com_APLICAR_MIGRACOES_e_banco_inacessivel_a_api_falha_no_startup_com_mensagem_clara()
    {
        using var api = new Producao(new()
        {
            ["Banco__EmMemoria"] = "false",
            ["APLICAR_MIGRACOES"] = "true",
            // Porta 1: conexao recusada na hora, sem esperar timeout.
            ["ConnectionStrings__Postgres"] = "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=2",
        });

        var subir = () => api.Fabrica.CreateClient();

        subir.Should().Throw<InvalidOperationException>().WithMessage("Migracoes (Production): falha ao migrar IdentidadeDbContext*");
    }

    // --- chaves do Data Protection ---

    [Fact]
    public void Com_Postgres_as_chaves_do_Data_Protection_vao_para_o_banco_da_Identidade()
    {
        // Sem APLICAR_MIGRACOES a API nao toca no banco no startup; a connection string nem precisa existir.
        using var api = new Producao(new()
        {
            ["Banco__EmMemoria"] = "false",
            ["ConnectionStrings__Postgres"] = "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x",
        });

        var opcoes = api.Fabrica.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value;

        opcoes.XmlRepository.Should().BeOfType<EntityFrameworkCoreXmlRepository<DuplaChance.Identidade.IdentidadeDbContext>>();
    }

    [Fact]
    public void Com_banco_em_memoria_as_chaves_nao_vao_para_o_banco()
    {
        using var api = new Producao(new());

        var opcoes = api.Fabrica.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value;

        // Nenhum repositorio configurado: o Data Protection usa o local padrao do ambiente (como antes).
        opcoes.XmlRepository.Should().BeNull();
    }

    // --- proxy reverso (X-Forwarded-For) no rate limit do login ---

    private static async Task<HttpStatusCode> LoginAsync(HttpClient http, string xForwardedFor)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/identidade/login")
        {
            Content = JsonContent.Create(new { login = "ninguem@teste.dev", senha = "errada123" }),
        };
        req.Headers.Add("X-Forwarded-For", xForwardedFor);
        return (await http.SendAsync(req)).StatusCode;
    }

    [Fact]
    public async Task Atras_do_proxy_o_limite_de_login_e_por_IP_real_do_cliente()
    {
        using var api = new Producao(new() { ["LimiteLogin__Requisicoes"] = "2" });
        var http = api.Fabrica.CreateClient();

        (await LoginAsync(http, "203.0.113.1")).Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync(http, "203.0.113.1")).Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync(http, "203.0.113.1")).Should().Be(HttpStatusCode.TooManyRequests);
        // Outro cliente atras do mesmo proxy tem a propria cota.
        (await LoginAsync(http, "203.0.113.2")).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task IP_forjado_pelo_cliente_no_inicio_do_cabecalho_nao_muda_a_cota()
    {
        // O proxy acrescenta o IP real no FIM; so o ultimo salto vale (ForwardLimit = 1).
        using var api = new Producao(new() { ["LimiteLogin__Requisicoes"] = "2" });
        var http = api.Fabrica.CreateClient();

        await LoginAsync(http, "203.0.113.1");
        await LoginAsync(http, "198.51.100.7, 203.0.113.1");

        (await LoginAsync(http, "198.51.100.8, 203.0.113.1")).Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Com_o_proxy_desligado_o_X_Forwarded_For_e_ignorado()
    {
        using var api = new Producao(new() { ["LimiteLogin__Requisicoes"] = "2", ["ProxyReverso__Habilitado"] = "false" });
        var http = api.Fabrica.CreateClient();

        await LoginAsync(http, "203.0.113.1");
        await LoginAsync(http, "203.0.113.2");

        // Sem confiar no cabecalho, os tres vem do mesmo IP (o da conexao).
        (await LoginAsync(http, "203.0.113.3")).Should().Be(HttpStatusCode.TooManyRequests);
    }
}
