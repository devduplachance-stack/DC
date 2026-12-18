using DuplaChance.Api;
using DuplaChance.Shared.Modules;
using Serilog;
using Serilog.Context;

var builder = WebApplication.CreateBuilder(args);

// --- Logs estruturados (Serilog). Cada aposta carrega um id que atravessa os modulos. ---
builder.Host.UseSerilog((ctx, cfg) => cfg
    .ReadFrom.Configuration(ctx.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console());

// --- Producao SEMPRE no Postgres (Npgsql, ConnectionStrings:Postgres). Banco:EmMemoria ausente ja e false;
// ligado por engano em Production, a API nao sobe (os dados sumiriam a cada restart). A unica excecao e
// explicita e so para os testes de integracao de Production: Banco:PermitirEmMemoriaEmProducao=true. ---
if (builder.Environment.IsProduction()
    && builder.Configuration.GetValue<bool>("Banco:EmMemoria")
    && !builder.Configuration.GetValue<bool>("Banco:PermitirEmMemoriaEmProducao"))
{
    throw new InvalidOperationException(
        "Banco:EmMemoria=true em Production: a API so roda com Postgres. Remova Banco__EmMemoria e configure ConnectionStrings__Postgres.");
}

// --- Modulos do monolito modular. Adicionar um modulo = adicionar uma linha aqui. ---
var modules = new IModule[]
{
    new DuplaChance.Identidade.IdentidadeModule(),
    new DuplaChance.Auditoria.AuditoriaModule(),
    new DuplaChance.Ingestao.IngestaoModule(),
    new DuplaChance.Risco.RiscoModule(),
    new DuplaChance.Carteira.CarteiraModule(),
    new DuplaChance.Orquestrador.OrquestradorModule(),
    new DuplaChance.BackOffice.BackOfficeModule(),
};
foreach (var m in modules)
    m.RegistrarServicos(builder.Services, builder.Configuration);
// Relatorio semanal por e-mail (numeros agregados de varios modulos; por isso mora aqui, na composicao).
builder.Services.AddRelatorioSemanal(builder.Configuration);
// Trilho "Apostas populares" da home (volume recente de apostas + preco do book; retrato em memoria).
builder.Services.AddApostasPopulares(builder.Configuration);

// --- Autorizacao. A autenticacao JWT (AddAuthentication + JwtBearer) e registrada pelo modulo
// Identidade, que tambem emite o token. Os endpoints declaram o acesso: os de cliente/gestao exigem token e perfil
// ([Authorize(Roles = ...)] / RequireAuthorization); so a vitrine, o login/cadastro, os escudos e os health checks
// sao publicos (AllowAnonymous), e os de dev so existem em Development. ---
builder.Services.AddAuthorization();
// JSON malformado / campo que nao converte: 400 com { codigo, motivo, campo } em vez de corpo vazio.
builder.Services.AddErrosDeRequisicao();

// --- Compressao (Brotli e Gzip) das respostas JSON: o /precos e grande e vai para o Brasil. Os tipos sao os padrao
// (application/json, text/*...): o SSE (text/event-stream) e as imagens ficam de fora. Fastest: pouca CPU. ---
builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
});
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    // Nulabilidade do C# no schema: string? vira nullable, o resto vira obrigatorio.
    c.SupportNonNullableReferenceTypes();
    c.UseAllOfToExtendReferenceSchemas();
    c.SchemaFilter<DuplaChance.Api.NulabilidadeNoSchema>();

    // Botao "Authorize" no Swagger: cole o token devolvido por POST /api/identidade/login.
    c.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "Token JWT de POST /api/identidade/login (sem o prefixo Bearer).",
    });
    c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        [new Microsoft.OpenApi.Models.OpenApiSecurityScheme
        {
            Reference = new Microsoft.OpenApi.Models.OpenApiReference
            {
                Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                Id = "Bearer",
            },
        }] = Array.Empty<string>(),
    });
});

// --- CORS: o frontend Next.js (dupla-chance-web) roda em outra origem. Vale em qualquer ambiente,
// so para as origens de Frontend:Origens (nunca "*"). Em dev, sem config, http://localhost:3000;
// fora de dev, sem config, nada e liberado (ver OrigensFrontend). ---
const string CorsFrontend = "frontend";
var cors = DuplaChance.Api.OrigensFrontend.Ler(builder.Configuration, builder.Environment.IsDevelopment());
if (cors.Origens.Length > 0)
{
    builder.Services.AddCors(o => o.AddPolicy(CorsFrontend, p => p
        .WithOrigins(cors.Origens)
        .AllowAnyHeader()
        .AllowAnyMethod()));
}

// --- Proxy reverso (Render): o IP real do cliente vem no X-Forwarded-For, resolvido pelo middleware
// ForwardedHeaders do ASP.NET Core (UseForwardedHeaders, primeiro do pipeline): daqui em diante
// Connection.RemoteIpAddress e o do cliente, e o rate limit do login chaveia por ele. Sem isto, todo mundo
// chega com o IP da infra do proxy e o limite vira um so para todos. Liga por padrao fora de Development;
// ProxyReverso:Habilitado (env ProxyReverso__Habilitado) forca ligado/desligado.
//
// ProxyReverso:SaltosConfiaveis (padrao 1) = ForwardLimit = quantos proxies CONFIAVEIS acrescentam uma
// entrada ao X-Forwarded-For na frente da API. O middleware consome so essas entradas, da DIREITA para a
// esquerda; o que o cliente forjar a esquerda nunca e lido.
//   Proxy do Render direto: ele acrescenta o IP do cliente -> "forjado, cliente" -> 1.
//   Outro proxy/CDN na frente do Render: ele acrescenta cliente e o proprio IP -> "forjado, cliente, proxy" -> 2.
// KnownNetworks/KnownProxies LIMPOS: o salto imediato e a infra do proxy (IP que nao da para listar);
// sem limpar, o cabecalho seria ignorado. Por isso so ligue quando o UNICO ingresso for o proxy. ---
var atrasDeProxy = builder.Configuration.GetValue<bool?>("ProxyReverso:Habilitado") ?? !builder.Environment.IsDevelopment();
if (atrasDeProxy)
{
    var saltos = builder.Configuration.GetValue<int?>("ProxyReverso:SaltosConfiaveis") ?? 1;
    if (saltos < 1)
        throw new InvalidOperationException("ProxyReverso:SaltosConfiaveis deve ser 1 ou mais (1 com o proxy do Render direto; 2 com outro proxy na frente).");
    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                             | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = saltos;
        o.KnownNetworks.Clear();
        o.KnownProxies.Clear();
    });
}

// --- Health checks: Postgres e, se configurado, Redis (feed morto entra na Semana 3). ---
// As connection strings de dev ficam no appsettings.Development.json; em producao vem de env.
// Sem ConnectionStrings:Redis (producao hoje), nao ha checagem de Redis e o /health nao depende dele.
var pg = builder.Configuration.GetConnectionString("Postgres");
var redis = builder.Configuration.GetConnectionString("Redis");
var health = builder.Services.AddHealthChecks();
var bancoEmMemoria = builder.Configuration.GetValue<bool>("Banco:EmMemoria");
if (!bancoEmMemoria)
{
    if (!string.IsNullOrWhiteSpace(pg))
        health.AddNpgSql(pg, name: "postgres");
    else
        // Sem connection string a API ainda sobe (o dotnet-ef monta este host em tempo de design),
        // mas o /health fica vermelho com o motivo, em vez de verde com o banco inacessivel.
        health.AddCheck("postgres", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy(
            "ConnectionStrings:Postgres nao configurada (Banco:EmMemoria = false)."));
}
if (!string.IsNullOrWhiteSpace(redis)) health.AddRedis(redis, name: "redis");

var app = builder.Build();

// Postgres: aplica as migracoes dos contextos dos modulos antes de qualquer IHostedService subir. Sempre em
// Development; fora de dev, so com APLICAR_MIGRACOES=true (ver MigracoesDev).
DuplaChance.Api.MigracoesDev.Aplicar(app);

if (cors.CuringaDescartado)
    app.Logger.LogWarning("CORS: \"*\" em {Secao} foi ignorado; liste as origens do frontend.", DuplaChance.Api.OrigensFrontend.Secao);
if (cors.Origens.Length == 0)
    app.Logger.LogWarning("CORS: nenhuma origem em {Secao}; o navegador nao conseguira chamar a API de outro site.", DuplaChance.Api.OrigensFrontend.Secao);
else
    app.Logger.LogInformation("CORS: origens liberadas {Origens}", string.Join(", ", cors.Origens));

// Primeiro de tudo: daqui em diante RemoteIpAddress/Scheme sao os do cliente (log, rate limit).
if (atrasDeProxy)
{
    // So para o log do login: guarda a cadeia original (o middleware abaixo consome os saltos confiaveis).
    app.Use((http, next) =>
    {
        http.Items[DuplaChance.Identidade.IdentidadeModule.ItemXForwardedForRecebido] = http.Request.Headers["X-Forwarded-For"].ToString();
        return next(http);
    });
    app.UseForwardedHeaders();
}

// Cabecalhos de seguranca em toda resposta (API JSON: nada de sniffing, de iframe nem de Referer para fora).
app.Use((http, next) =>
{
    var h = http.Response.Headers;
    h.XContentTypeOptions = "nosniff";
    h.XFrameOptions = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    // Cache: o que nao declara nada nao e guardado por ninguem (navegador, CDN, proxy). So as rotas publicas e iguais
    // para todos declaram cache de borda (CacheavelNaBorda) e os escudos, o proprio max-age.
    if (http.Request.Path.StartsWithSegments("/api"))
        http.Response.OnStarting(() =>
        {
            if (string.IsNullOrEmpty(http.Response.Headers.CacheControl))
                http.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    return next(http);
});
// HSTS so em Producao (HTTPS garantido pelo Render; o esquema ja e o do cliente pelo ForwardedHeaders acima).
if (app.Environment.IsProduction())
    app.UseHsts();

// Compressao das respostas, menos nas de identidade (tokens): sem compressao ali, nada de ataque estilo BREACH.
app.UseWhen(http => !http.Request.Path.StartsWithSegments("/api/identidade"), ramo => ramo.UseResponseCompression());

app.UseSerilogRequestLogging();

// Correlation: um BetId/RequestId por requisicao no log.
app.Use(async (http, next) =>
{
    using (LogContext.PushProperty("RequestId", http.TraceIdentifier))
        await next();
});

if (cors.Origens.Length > 0)
    app.UseCors(CorsFrontend);

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Depois do CORS (a resposta de erro sai com os cabecalhos de origem) e antes dos endpoints.
app.UseErrosDeRequisicao();

app.UseAuthentication();
app.UseAuthorization();

// Rate limiter nativo: aplica as politicas declaradas nos endpoints (ex.: login por IP). O IP ja e o
// do cliente quando ha proxy reverso (UseForwardedHeaders la em cima).
app.UseRateLimiter();

// /health: startup/readiness (Postgres alcancavel; sem feed, sem auth). /health/live: liveness, so "o
// processo responde" (nenhuma checagem): uma queda do banco nao faz o Render reiniciar a instancia.
app.MapHealthChecks("/health").AllowAnonymous();
app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => false })
    .AllowAnonymous();
app.MapGet("/", () => Results.Ok(new { app = "Dupla Chance API", status = "ok", ambiente = "teste" }));

foreach (var m in modules)
    m.MapearEndpoints(app);
app.MapApostasPopulares();

app.Run();

/// <summary>Exposto para os testes de integracao (WebApplicationFactory&lt;Program&gt;).</summary>
public partial class Program { }
