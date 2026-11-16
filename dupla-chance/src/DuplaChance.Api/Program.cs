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
    new DuplaChance.Ingestao.IngestaoModule(),
    new DuplaChance.Risco.RiscoModule(),
    new DuplaChance.Carteira.CarteiraModule(),
    new DuplaChance.Orquestrador.OrquestradorModule(),
    new DuplaChance.BackOffice.BackOfficeModule(),
};
foreach (var m in modules)
    m.RegistrarServicos(builder.Services, builder.Configuration);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// --- Health checks: Postgres e Redis (feed morto entra na Semana 3). ---
var pg = builder.Configuration.GetConnectionString("Postgres");
var redis = builder.Configuration.GetConnectionString("Redis");
var health = builder.Services.AddHealthChecks();
if (!string.IsNullOrWhiteSpace(pg)) health.AddNpgSql(pg, name: "postgres");
if (!string.IsNullOrWhiteSpace(redis)) health.AddRedis(redis, name: "redis");

var app = builder.Build();

app.UseSerilogRequestLogging();

// Correlation: um BetId/RequestId por requisicao no log.
app.Use(async (http, next) =>
{
    using (LogContext.PushProperty("RequestId", http.TraceIdentifier))
        await next();
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapHealthChecks("/health");
app.MapGet("/", () => Results.Ok(new { app = "Dupla Chance API", status = "ok", ambiente = "teste" }));

foreach (var m in modules)
    m.MapearEndpoints(app);

app.Run();
