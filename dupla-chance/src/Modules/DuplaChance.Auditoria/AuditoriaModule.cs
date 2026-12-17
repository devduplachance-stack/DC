using DuplaChance.Shared.Contracts;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DuplaChance.Auditoria;

/// <summary>
/// Trilha de auditoria das acoes de gestao (credito, liquidacao, bloqueio/desbloqueio): quem fez,
/// em quem, o que e quando. Os outros modulos escrevem pela porta IRegistroAuditoria (Seguranca).
/// </summary>
public sealed class AuditoriaModule : IModule
{
    public string Nome => "Auditoria";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<AuditoriaDbContext>(o =>
        {
            // Dev sem Postgres: banco em memoria, perdido ao reiniciar. Nunca ligar fora de dev.
            if (config.GetValue<bool>("Banco:EmMemoria"))
                o.UseInMemoryDatabase("auditoria");
            else
                o.UseNpgsql(config.GetConnectionString("Postgres"));
        });
        services.AddScoped<AuditoriaService>();
        services.AddScoped<IRegistroAuditoria>(sp => sp.GetRequiredService<AuditoriaService>());
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/auditoria", [Authorize(Roles = Perfis.Gestao)]
            Results<Ok<List<EventoAuditoriaResposta>>, BadRequest<ErroAuditoria>>
            (Guid? clienteId, string? acao, DateTimeOffset? de, DateTimeOffset? ate, int? limite, AuditoriaService auditoria) =>
        {
            AcaoAuditoria? filtroAcao = null;
            if (!string.IsNullOrWhiteSpace(acao))
            {
                if (!Enum.TryParse<AcaoAuditoria>(acao, ignoreCase: true, out var a) || !Enum.IsDefined(a))
                    return TypedResults.BadRequest(new ErroAuditoria(
                        $"ação inválida (use {string.Join(", ", Enum.GetNames<AcaoAuditoria>())})"));
                filtroAcao = a;
            }
            if (de is { } d && ate is { } t && d > t)
                return TypedResults.BadRequest(new ErroAuditoria("'de' deve ser anterior ou igual a 'ate'"));

            var registros = auditoria.Consultar(new FiltroAuditoria(
                clienteId, filtroAcao, de, ate, limite ?? AuditoriaService.LimitePadrao));
            return TypedResults.Ok(registros.Select(EventoAuditoriaResposta.De).ToList());
        })
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .WithTags("Auditoria");
    }
}

/// <summary>
/// Evento da trilha (GET /api/auditoria). Detalhes: valores como texto invariante. AtorEmail: e-mail
/// de quem fez, gravado no momento da acao; null em registros antigos (a tela mostra o AtorUsuarioId).
/// AtorSistema: acao automatica (fechamento, bloqueio por pendencia vencida), calculado aqui a partir
/// do ator ser o Ator.Sistema, para o front nao depender do id fixo.
/// </summary>
public sealed record EventoAuditoriaResposta(
    long Id,
    string Acao,
    Guid AtorUsuarioId,
    string? AtorEmail,
    string AtorPerfil,
    bool AtorSistema,
    Guid? ClienteId,
    Guid? BilheteId,
    Dictionary<string, string?> Detalhes,
    DateTimeOffset Em)
{
    public static EventoAuditoriaResposta De(RegistroAuditoria r) => new(
        r.Id, r.Acao.ToString(), r.AtorUsuarioId, r.AtorEmail, r.AtorPerfil,
        r.AtorUsuarioId == Ator.Sistema.UsuarioId, r.ClienteId, r.BilheteId, r.LerDetalhes(), r.Em);
}

/// <summary>Corpo de erro: Motivo em frase legivel e Codigo estavel (CodigosErro) para o front mapear.</summary>
public sealed record ErroAuditoria(string Motivo, string Codigo = CodigosErro.RequisicaoInvalida);
