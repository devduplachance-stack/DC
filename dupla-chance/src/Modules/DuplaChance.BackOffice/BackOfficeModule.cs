using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DuplaChance.BackOffice;

/// <summary>
/// Telas de administrador e gerente: fechamento, clientes, descarrego, relatorios, auditoria.
/// Semana 2 e 4.
/// </summary>
public sealed class BackOfficeModule : IModule
{
    public string Nome => "BackOffice";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config) { }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/backoffice/status", () => Results.Ok(new { modulo = "BackOffice", estado = "stub" }))
                 .WithTags("BackOffice");
    }
}
