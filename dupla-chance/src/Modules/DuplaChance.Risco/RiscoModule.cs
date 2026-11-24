using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DuplaChance.Risco;

public sealed class RiscoModule : IModule
{
    public string Nome => "Risco";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.Configure<ParametrosRisco>(config.GetSection("Risco"));
        services.AddSingleton<IRiskEvaluator, RiskEvaluator>();
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/risco/parametros", (Microsoft.Extensions.Options.IOptions<ParametrosRisco> p)
            => Results.Ok(p.Value))
            .RequireAuthorization(new AuthorizeAttribute { Roles = Perfis.Gestao })
            .WithTags("Risco");
    }
}
