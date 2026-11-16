using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DuplaChance.Orquestrador;

public sealed class OrquestradorModule : IModule
{
    public string Nome => "Orquestrador";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.AddScoped<IBetAcceptanceService, BetAcceptanceService>();
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/apostas", () => Results.Ok(new { estado = "stub", nota = "Semana 3" }))
                 .WithTags("Apostas");
    }
}
