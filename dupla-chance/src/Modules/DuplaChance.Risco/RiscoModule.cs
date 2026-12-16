using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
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

        // Publico (anonimo, como a vitrine): so os limites que a tela precisa para nao oferecer o que o aceite recusaria
        // (ex.: celula do placar exato acima da odd maxima por selecao aparece desabilitada).
        endpoints.MapGet("/api/risco/limites", Ok<LimitesPublicosResposta> (Microsoft.Extensions.Options.IOptions<ParametrosRisco> p)
            => TypedResults.Ok(new LimitesPublicosResposta(p.Value.OddMaximaPorSelecao, p.Value.TetoOddCombinada, p.Value.TetoRetornoPorBilhete)))
            .AllowAnonymous()
            .WithTags("Risco");
    }
}

/// <summary>Limites da casa que a tela publica usa (GET /api/risco/limites, anonimo).</summary>
public sealed record LimitesPublicosResposta(decimal OddMaximaPorSelecao, decimal TetoOddCombinada, decimal TetoRetornoPorBilhete);
