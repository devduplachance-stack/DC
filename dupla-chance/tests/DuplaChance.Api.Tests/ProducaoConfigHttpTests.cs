using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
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
                ["Banco__PermitirEmMemoriaEmProducao"] = "true", // so os testes: Production real exige Postgres
                ["Jwt__Chave"] = ChaveJwtTeste,
                ["Admin__Email"] = null,
                ["Admin__Senha"] = null,
                ["ProxyReverso__SaltosConfiaveis"] = null,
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

    // --- deploy (Render): provider, health, SSE cross-origin, cadastro com credito, admin inicial ---

    [Fact]
    public void Em_Production_sem_Banco_EmMemoria_todos_os_contextos_usam_Npgsql()
    {
        // Como no Render: Banco__EmMemoria ausente. Sem APLICAR_MIGRACOES, nada toca no banco no startup.
        using var api = new Producao(new()
        {
            ["Banco__EmMemoria"] = null,
            ["Banco__PermitirEmMemoriaEmProducao"] = null,
            ["ConnectionStrings__Postgres"] = "Host=127.0.0.1;Port=1;Database=dc;Username=x;Password=x",
        });

        using var escopo = api.Fabrica.Services.CreateScope();
        var sp = escopo.ServiceProvider;
        Microsoft.EntityFrameworkCore.DbContext[] contextos =
        [
            sp.GetRequiredService<DuplaChance.Identidade.IdentidadeDbContext>(),
            sp.GetRequiredService<DuplaChance.Auditoria.AuditoriaDbContext>(),
            sp.GetRequiredService<DuplaChance.Carteira.CarteiraDbContext>(),
            sp.GetRequiredService<DuplaChance.Orquestrador.OrquestradorDbContext>(),
            sp.GetRequiredService<DuplaChance.Ingestao.Escudos.EscudosDbContext>(),
            sp.GetRequiredService<DuplaChance.BackOffice.BackOfficeDbContext>(),
        ];
        contextos.Should().OnlyContain(c => c.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL");
    }

    [Fact]
    public void Em_Production_Banco_EmMemoria_ligado_por_engano_impede_o_startup()
    {
        using var api = new Producao(new() { ["Banco__PermitirEmMemoriaEmProducao"] = null });

        var subir = () => api.Fabrica.CreateClient();

        subir.Should().Throw<InvalidOperationException>().WithMessage("Banco:EmMemoria=true em Production*");
    }

    [Fact]
    public async Task Health_live_responde_mesmo_sem_banco_e_sem_token()
    {
        using var api = new Producao(new() { ["Banco__EmMemoria"] = "false" });
        var http = api.Fabrica.CreateClient();

        (await http.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await http.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SSE_de_precos_libera_a_origem_do_front_e_nao_bufferiza()
    {
        const string front = "https://dupla-chance.vercel.app";
        using var api = new Producao(new() { ["Frontend__Origens"] = front });
        var http = api.Fabrica.CreateClient();
        using var cancelar = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var req = new HttpRequestMessage(HttpMethod.Get, "/api/ingestao/precos/stream");
        req.Headers.Add("Origin", front);
        using var r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancelar.Token);

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        r.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        r.Headers.GetValues("Access-Control-Allow-Origin").Single().Should().Be(front);
        r.Headers.GetValues("X-Accel-Buffering").Single().Should().Be("no");
        cancelar.Cancel();
    }

    [Fact]
    public async Task SSE_de_bilhetes_aceita_o_preflight_com_Authorization_do_front()
    {
        const string front = "https://dupla-chance.vercel.app";
        using var api = new Producao(new() { ["Frontend__Origens"] = front });

        var req = new HttpRequestMessage(HttpMethod.Options, "/api/bilhetes/stream");
        req.Headers.Add("Origin", front);
        req.Headers.Add("Access-Control-Request-Method", "GET");
        req.Headers.Add("Access-Control-Request-Headers", "authorization");
        var r = await api.Fabrica.CreateClient().SendAsync(req);

        r.Headers.GetValues("Access-Control-Allow-Origin").Single().Should().Be(front);
        r.Headers.GetValues("Access-Control-Allow-Headers").Single().Should().Contain("authorization");
    }

    private static async Task<(Guid ClienteId, string Token)> CadastrarAsync(HttpClient http)
    {
        var email = $"prod-{Guid.NewGuid():N}@teste.dev";
        var c = await http.PostAsJsonAsync("/api/identidade/cadastro", new
        {
            login = email, senha = "senha-forte-123", nome = "Cliente Prod", cpf = ApiFixture.CpfAleatorio(),
            dataNascimento = "1990-01-01", chavePix = email, aceiteRegulamento = true,
            celular = ApiFixture.Celular, endereco = ApiFixture.Endereco,
        });
        c.StatusCode.Should().Be(HttpStatusCode.Created, await c.Content.ReadAsStringAsync());
        var clienteId = (await ApiFixture.LerAsync(c)).GetProperty("clientId").GetGuid();
        var login = await http.PostAsJsonAsync("/api/identidade/login", new { login = email, senha = "senha-forte-123" });
        return (clienteId, (await ApiFixture.LerAsync(login)).GetProperty("token").GetString()!);
    }

    private static async Task<System.Text.Json.JsonElement> GetAsync(HttpClient http, string rota, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, rota);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var r = await http.SendAsync(req);
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        return await ApiFixture.LerAsync(r);
    }

    [Fact]
    public async Task Cliente_novo_nasce_com_saldo_zero_e_so_o_gerente_admin_libera_credito()
    {
        var email = $"admin-{Guid.NewGuid():N}@duplachance.app";
        using var api = new Producao(new() { ["Admin__Email"] = email, ["Admin__Senha"] = "Senha-Forte-Prod-1" });
        var http = api.Fabrica.CreateClient();

        var (clienteId, token) = await CadastrarAsync(http);
        (await GetAsync(http, $"/api/carteira/{clienteId}/saldo", token)).GetProperty("saldo").GetDecimal().Should().Be(0m);
        (await GetAsync(http, $"/api/carteira/{clienteId}/extrato", token)).GetArrayLength().Should().Be(0);

        // Fluxo de sempre: gestao libera (CreditoService: extrato + auditoria).
        var admin = (await ApiFixture.LerAsync(await http.PostAsJsonAsync("/api/identidade/login",
            new { login = email, senha = "Senha-Forte-Prod-1" }))).GetProperty("token").GetString()!;
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/carteira/creditos")
        {
            Content = JsonContent.Create(new { clienteId, valor = 500m }),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", admin);
        (await http.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await GetAsync(http, $"/api/carteira/{clienteId}/saldo", token)).GetProperty("saldo").GetDecimal().Should().Be(500m);
        (await GetAsync(http, $"/api/carteira/{clienteId}/extrato", token)).EnumerateArray()
            .Select(l => (l.GetProperty("tipo").GetString(), l.GetProperty("valor").GetDecimal()))
            .Should().Equal(("CreditoLiberado", 500m));
    }

    // --- IP do cliente atras do proxy do Render (ForwardedHeaders, ProxyReverso:SaltosConfiaveis) ---

    /// <summary>Guarda o IP de cliente que o endpoint de login registra (o mesmo do rate limit).</summary>
    private sealed class LogsDeLogin : ILoggerProvider
    {
        public List<string> Ips { get; } = [];
        public ILogger CreateLogger(string categoria) => new Logger(this, categoria);
        public void Dispose() { }

        private sealed class Logger(LogsDeLogin dono, string categoria) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel nivel, EventId id, TState estado, Exception? ex, Func<TState, Exception?, string> f)
            {
                if (categoria != DuplaChance.Identidade.IdentidadeModule.LogLogin || estado is not IEnumerable<KeyValuePair<string, object?>> campos)
                    return;
                lock (dono.Ips)
                    dono.Ips.Add(campos.First(c => c.Key == "IpCliente").Value?.ToString() ?? "");
            }
        }
    }

    private static (HttpClient Http, LogsDeLogin Logs) ComLogsDeLogin(Producao api)
    {
        var logs = new LogsDeLogin();
        var fabrica = api.Fabrica.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<ILoggerFactory>(LoggerFactory.Create(l => l.AddProvider(logs)))));
        return (fabrica.CreateClient(), logs);
    }

    [Theory]
    // Proxy do Render direto: ele acrescenta o IP do cliente; o cliente forjou a esquerda.
    [InlineData("1", "198.51.100.66, 203.0.113.10", "203.0.113.10")]
    // Outro proxy na frente do Render: "forjado, cliente_real, proxy" -> 2 saltos confiaveis.
    [InlineData("2", "198.51.100.66, 203.0.113.10, 35.191.0.5", "203.0.113.10")]
    // Varios valores forjados a esquerda: nenhum e lido.
    [InlineData("2", "10.0.0.1, 198.51.100.66, 203.0.113.10, 35.191.0.5", "203.0.113.10")]
    // A MESMA cadeia com 1 salto so: resolve o IP do proxy. Configuracao errada para esse ingresso; e o
    // caso que o log de login mostra no 1o deploy (corrigir ProxyReverso__SaltosConfiaveis).
    [InlineData("1", "198.51.100.66, 203.0.113.10, 35.191.0.5", "35.191.0.5")]
    public async Task IP_de_cliente_resolvido_consome_so_os_saltos_confiaveis_da_direita(string saltos, string xff, string esperado)
    {
        using var api = new Producao(new() { ["ProxyReverso__SaltosConfiaveis"] = saltos });
        var (http, logs) = ComLogsDeLogin(api);

        await LoginAsync(http, xff);

        logs.Ips.Should().Equal(esperado);
    }

    [Fact]
    public async Task Anti_spoof_forjar_a_esquerda_nao_cria_balde_novo_e_cada_cliente_tem_o_seu()
    {
        // Ingresso com LB externo (2 saltos): "forjado, cliente_real, proxy_google". Limite: 2 por janela.
        using var api = new Producao(new() { ["ProxyReverso__SaltosConfiaveis"] = "2", ["LimiteLogin__Requisicoes"] = "2" });
        var (http, logs) = ComLogsDeLogin(api);

        (await LoginAsync(http, "198.51.100.1, 203.0.113.10, 35.191.0.5")).Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync(http, "198.51.100.2, 203.0.113.10, 35.191.0.5")).Should().Be(HttpStatusCode.Unauthorized);
        // Trocar o forjado nao ajuda: o balde e o do cliente_real, ja cheio.
        (await LoginAsync(http, "198.51.100.3, 203.0.113.10, 35.191.0.5")).Should().Be(HttpStatusCode.TooManyRequests);
        // Outro cliente, mesmo proxy: balde proprio (nao e um limite global).
        (await LoginAsync(http, "198.51.100.1, 203.0.113.20, 35.191.0.5")).Should().Be(HttpStatusCode.Unauthorized);

        // Tentativas que chegaram ao endpoint (a recusada pelo limite nao chega): sempre o IP real.
        logs.Ips.Should().Equal("203.0.113.10", "203.0.113.10", "203.0.113.20");
    }

    [Fact]
    public void SaltosConfiaveis_invalido_impede_o_startup()
    {
        using var api = new Producao(new() { ["ProxyReverso__SaltosConfiaveis"] = "0" });

        var subir = () => api.Fabrica.CreateClient();

        subir.Should().Throw<InvalidOperationException>().WithMessage("ProxyReverso:SaltosConfiaveis*");
    }

    [Fact]
    public async Task Admin_inicial_vem_do_ambiente_e_entra_como_Admin()
    {
        var email = $"admin-{Guid.NewGuid():N}@duplachance.app";
        using var api = new Producao(new() { ["Admin__Email"] = email, ["Admin__Senha"] = "Senha-Forte-Prod-1" });
        var http = api.Fabrica.CreateClient();

        var login = await http.PostAsJsonAsync("/api/identidade/login", new { login = email, senha = "Senha-Forte-Prod-1" });

        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        (await ApiFixture.LerAsync(login)).GetProperty("perfil").GetString().Should().Be("Admin");
    }

    [Fact]
    public async Task Admin_inicial_sem_senha_ou_com_senha_curta_nao_e_criado()
    {
        var email = $"admin-{Guid.NewGuid():N}@duplachance.app";
        using var api = new Producao(new() { ["Admin__Email"] = email, ["Admin__Senha"] = "curta" });
        var http = api.Fabrica.CreateClient();

        var login = await http.PostAsJsonAsync("/api/identidade/login", new { login = email, senha = "curta" });

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
