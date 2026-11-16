using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DuplaChance.Carteira;

public sealed class CarteiraModule : IModule
{
    public string Nome => "Carteira";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<CarteiraDbContext>(o =>
            o.UseNpgsql(config.GetConnectionString("Postgres")));
        services.AddScoped<IWalletService, WalletService>();
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/carteira/status", () => Results.Ok(new { modulo = "Carteira", estado = "stub" }))
                 .WithTags("Carteira");
    }
}
