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

// --- CORS so em dev: o frontend Next.js (dupla-chance-web) roda em outra porta. ---
// Em producao, liberar so a origem real do site (configuracao, nunca "*").
const string CorsFrontendDev = "frontend-dev";
if (builder.Environment.IsDevelopment())
{
    var origens = builder.Configuration.GetSection("Frontend:Origens").Get<string[]>()
                  ?? new[] { "http://localhost:3000" };
    builder.Services.AddCors(o => o.AddPolicy(CorsFrontendDev, p => p
        .WithOrigins(origens)
        .AllowAnyHeader()
        .AllowAnyMethod()));
}

// --- Health checks: Postgres e Redis (feed morto entra na Semana 3). ---
var pg = builder.Configuration.GetConnectionString("Postgres");
var redis = builder.Configuration.GetConnectionString("Redis");
var health = builder.Services.AddHealthChecks();
var bancoEmMemoria = builder.Configuration.GetValue<bool>("Banco:EmMemoria");
if (!bancoEmMemoria && !string.IsNullOrWhiteSpace(pg)) health.AddNpgSql(pg, name: "postgres");
if (!string.IsNullOrWhiteSpace(redis)) health.AddRedis(redis, name: "redis");

var app = builder.Build();

// Dev + Postgres: aplica as migracoes dos 4 contextos antes de qualquer IHostedService subir.
DuplaChance.Api.MigracoesDev.Aplicar(app);

app.UseSerilogRequestLogging();

// Correlation: um BetId/RequestId por requisicao no log.
app.Use(async (http, next) =>
{
    using (LogContext.PushProperty("RequestId", http.TraceIdentifier))
        await next();
});

if (app.Environment.IsDevelopment())
{
    app.UseCors(CorsFrontendDev);
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseAuthentication();
app.UseAuthorization();

// Rate limiter nativo: aplica as politicas declaradas nos endpoints (ex.: login por IP).
// Atras de proxy, configurar o ForwardedHeaders (X-Forwarded-For) ANTES desta linha.
app.UseRateLimiter();

app.MapHealthChecks("/health");
app.MapGet("/", () => Results.Ok(new { app = "Dupla Chance API", status = "ok", ambiente = "teste" }));

foreach (var m in modules)
    m.MapearEndpoints(app);

app.Run();

/// <summary>Exposto para os testes de integracao (WebApplicationFactory&lt;Program&gt;).</summary>
public partial class Program { }
