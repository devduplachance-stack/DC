using DuplaChance.Shared.Modules;
using Serilog;
using Serilog.Context;

var builder = WebApplication.CreateBuilder(args);

// --- Logs estruturados (Serilog). Cada aposta carrega um id que atravessa os modulos. ---
builder.Host.UseSerilog((ctx, cfg) => cfg
    .ReadFrom.Configuration(ctx.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console());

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

// --- Autorizacao. A autenticacao JWT (AddAuthentication + JwtBearer) e registrada pelo modulo
// Identidade, que tambem emite o token. Neste incremento NENHUM endpoint exige [Authorize]:
// os endpoints de dev continuam abertos. ---
builder.Services.AddAuthorization();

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

// --- Proxy reverso (Railway): o IP real do cliente vem no X-Forwarded-For. Sem isto, todo mundo
// chega com o IP do proxy e o rate limit do login vira um limite unico para todos. Liga por padrao
// fora de Development; ProxyReverso:Habilitado (env ProxyReverso__Habilitado) forca ligado/desligado.
// So use ligado quando o UNICO ingresso for o proxy (caso do Railway): com KnownNetworks/KnownProxies
// limpos, qualquer origem que alcance a API direto poderia forjar o cabecalho. ForwardLimit = 1 (padrao)
// usa so o ultimo salto, o que o proxy da plataforma acrescenta; valores anteriores, que o cliente
// poderia inventar, sao ignorados. ---
var atrasDeProxy = builder.Configuration.GetValue<bool?>("ProxyReverso:Habilitado") ?? !builder.Environment.IsDevelopment();
if (atrasDeProxy)
{
    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                             | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = 1;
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
    app.UseForwardedHeaders();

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

app.UseAuthentication();
app.UseAuthorization();

// Rate limiter nativo: aplica as politicas declaradas nos endpoints (ex.: login por IP). O IP ja e o
// do cliente quando ha proxy reverso (UseForwardedHeaders la em cima).
app.UseRateLimiter();

app.MapHealthChecks("/health");
app.MapGet("/", () => Results.Ok(new { app = "Dupla Chance API", status = "ok", ambiente = "teste" }));

foreach (var m in modules)
    m.MapearEndpoints(app);

app.Run();

/// <summary>Exposto para os testes de integracao (WebApplicationFactory&lt;Program&gt;).</summary>
public partial class Program { }
