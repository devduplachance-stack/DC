using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DuplaChance.Ingestao;

public sealed class IngestaoModule : IModule
{
    public string Nome => "Ingestao";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton<IOddsIngestionPort, ApiFootballAdapter>();
        // TODO Semana 3: registrar HttpClient da API-Football + worker de ingestao + conexao Redis.
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/ingestao/status", () => Results.Ok(new { modulo = "Ingestao", estado = "stub" }))
                 .WithTags("Ingestao");
    }
}
