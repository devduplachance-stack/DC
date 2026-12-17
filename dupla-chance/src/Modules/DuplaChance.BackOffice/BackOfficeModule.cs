using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DuplaChance.BackOffice;

/// <summary>
/// Telas de administrador e gerente: fechamento, clientes, descarrego, relatorios, auditoria.
/// Hoje: o fator de ajuste global das odds (so Admin), que a Ingestao aplica via IAjusteOddsPort.
/// </summary>
public sealed class BackOfficeModule : IModule
{
    public string Nome => "BackOffice";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<BackOfficeDbContext>(o =>
        {
            // Dev sem Postgres: banco em memoria, perdido ao reiniciar. Nunca ligar fora de dev.
            if (config.GetValue<bool>("Banco:EmMemoria"))
                o.UseInMemoryDatabase("backoffice");
            else
                o.UseNpgsql(config.GetConnectionString("Postgres"));
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<FatorOddsVigente>();
        services.AddSingleton<IAjusteOddsPort>(sp => sp.GetRequiredService<FatorOddsVigente>());
        services.AddScoped<FatorOddsService>();
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/backoffice/status", () => Results.Ok(new { modulo = "BackOffice", estado = "stub" }))
                 .WithTags("BackOffice");

        var admin = new AuthorizeAttribute { Roles = Perfis.Admin };

        endpoints.MapGet("/api/backoffice/fator-odds", Ok<FatorOddsResposta> (FatorOddsService fator) =>
            TypedResults.Ok(FatorOddsResposta.De(fator.Obter())))
            .RequireAuthorization(admin)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .WithTags("BackOffice");

        // Alterar e zerar (fatorPercentual = 0) pelo mesmo POST. Vale na hora para display e aceite.
        endpoints.MapPost("/api/backoffice/fator-odds", async Task<Results<Ok<FatorOddsResposta>, BadRequest<ErroBackOffice>, UnauthorizedHttpResult>> (
            AlterarFatorOddsRequest req, HttpContext http, FatorOddsService fator, CancellationToken ct) =>
        {
            if (http.User.Ator() is not { } ator)
                return TypedResults.Unauthorized();

            var r = await fator.AlterarAsync(req.FatorPercentual, ator, ct);
            return r.Erro is { } erro
                ? TypedResults.BadRequest(new ErroBackOffice(erro))
                : TypedResults.Ok(FatorOddsResposta.De(r.Estado!));
        })
            .RequireAuthorization(admin)
            .Produces(StatusCodes.Status403Forbidden)
            .WithTags("BackOffice");
    }
}

/// <summary>Novo fator, em pontos percentuais com sinal (ex.: -5, 10, 0 para voltar ao padrao).</summary>
public sealed record AlterarFatorOddsRequest(decimal FatorPercentual);

/// <summary>
/// Fator vigente e a faixa permitida. AtualizadoEm/AtualizadoPor: ultima alteracao (null enquanto
/// ninguem mudou o padrao; AtualizadoPor tambem null se o token nao tinha e-mail).
/// </summary>
public sealed record FatorOddsResposta(
    decimal FatorPercentual,
    decimal Minimo,
    decimal Maximo,
    decimal Padrao,
    DateTimeOffset? AtualizadoEm,
    string? AtualizadoPor)
{
    public static FatorOddsResposta De(FatorOddsEstado e) => new(
        e.FatorPercentual, FatorOdds.Minimo, FatorOdds.Maximo, FatorOdds.Padrao, e.AtualizadoEm, e.AtualizadoPor);
}

/// <summary>Corpo de erro: Motivo em frase legivel e Codigo estavel (CodigosErro) para o front mapear.</summary>
public sealed record ErroBackOffice(string Motivo, string Codigo = CodigosErro.RequisicaoInvalida);
