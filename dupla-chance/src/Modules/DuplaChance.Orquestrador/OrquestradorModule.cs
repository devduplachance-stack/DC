using System.Security.Claims;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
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
using Microsoft.Extensions.Hosting;

namespace DuplaChance.Orquestrador;

public sealed class OrquestradorModule : IModule
{
    public string Nome => "Orquestrador";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<OrquestradorDbContext>(o =>
        {
            // Dev sem Postgres: banco em memoria, perdido ao reiniciar. Nunca ligar fora de dev.
            if (config.GetValue<bool>("Banco:EmMemoria"))
                o.UseInMemoryDatabase("orquestrador");
            else
                o.UseNpgsql(config.GetConnectionString("Postgres"));
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IBetAcceptanceService, BetAcceptanceService>();
        services.AddScoped<LiquidacaoService>();
        services.AddScoped<IBilheteConsulta, BilheteConsulta>();
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        // So Cliente aposta, e sempre na propria carteira: o cliente vem da claim do token.
        // O ClienteId do corpo e ignorado (campo vestigial do DTO).
        endpoints.MapPost("/api/apostas", [Authorize(Roles = Perfis.Cliente)]
            Results<Ok<ApostaResposta>, UnprocessableEntity<ApostaResposta>, BadRequest<ErroOrquestrador>, ForbidHttpResult>
            (ApostaRequest req, ClaimsPrincipal usuario, IBetAcceptanceService servico) =>
        {
            if (usuario.ClientIdDoToken() is not { } clienteId)
                return TypedResults.Forbid(); // token de Cliente sem clientId: nao da para saber de quem e a aposta

            if (!Enum.TryParse<BetType>(req.Tipo, ignoreCase: true, out var tipo) || !Enum.IsDefined(tipo))
                return TypedResults.BadRequest(new ErroOrquestrador("tipo de aposta inválido (use Simples ou Multipla)"));
            if (req.Selecoes is null || req.Selecoes.Count == 0)
                return TypedResults.BadRequest(new ErroOrquestrador("informe ao menos uma seleção"));

            var aposta = new BetSlipInput(
                new ClientId(clienteId),
                tipo,
                req.Selecoes.Select(s => new BetSelectionInput(
                    new FixtureId(s.Evento), new MarketId(s.Mercado), new SelectionId(s.Selecao),
                    s.Odd, s.Versao)).ToList(),
                new Money(req.Valor),
                req.RequestId ?? "");

            var r = servico.Apostar(aposta);

            var corpo = new ApostaResposta(
                r.Status.ToString(),
                r.BetId?.Value,
                r.OddTotal,
                r.RetornoPossivel?.Amount,
                r.Status == PlacementStatus.EnviadaParaDescarrego,
                r.Motivo);
            return r.Status == PlacementStatus.Recusada ? TypedResults.UnprocessableEntity(corpo) : TypedResults.Ok(corpo);
        }).WithTags("Apostas");

        // ---- So em dev ----
        // Em producao a liquidacao nao e chamada a mao: vira o fluxo do gerente no back-office
        // (com auditoria) e a apuracao automatica pelos resultados do feed.
        var ambiente = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
        if (!ambiente.IsDevelopment())
            return;

        // Gerente/Admin: qualquer cliente (clienteId opcional). Cliente: so os proprios, qualquer que
        // seja o clienteId pedido.
        endpoints.MapGet("/api/bilhetes",
            Results<Ok<List<BilheteResposta>>, BadRequest<ErroOrquestrador>, ForbidHttpResult>
            (string? status, Guid? clienteId, ClaimsPrincipal usuario, OrquestradorDbContext db) =>
        {
            var acesso = usuario.FiltroDeCliente(clienteId);
            if (!acesso.Permitido)
                return TypedResults.Forbid();

            var consulta = db.Bilhetes.AsNoTracking().Include(b => b.Selecoes).AsQueryable();
            if (acesso.ClienteId is { } cliente)
                consulta = consulta.Where(b => b.ClientId == cliente);
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<StatusBilhete>(status, ignoreCase: true, out var filtro) || !Enum.IsDefined(filtro))
                    return TypedResults.BadRequest(new ErroOrquestrador("status inválido (use Aberto, Ganho ou Perdido)"));
                consulta = consulta.Where(b => b.Status == filtro);
            }

            return TypedResults.Ok(consulta.ToList().OrderBy(b => b.CriadoEm).Select(b => new BilheteResposta(
                b.Id,
                b.ClientId,
                b.Tipo.ToString(),
                b.Valor,
                b.OddTotal,
                b.PremioPotencial,
                b.Status.ToString(),
                b.MesaDeRisco,
                b.CriadoEm,
                b.LiquidadoEm,
                b.Selecoes.Select(s => new BilheteSelecaoResposta(s.SelectionId, s.MarketId, s.FixtureId, s.Odd)).ToList()))
                .ToList());
        }).RequireAuthorization().WithTags("Bilhetes (dev)");

        endpoints.MapPost("/api/bilhetes/{bilheteId:guid}/liquidar", [Authorize(Roles = Perfis.Gestao)]
            Results<Ok<LiquidacaoResposta>, NotFound<ErroOrquestrador>, BadRequest<ErroOrquestrador>>
            (Guid bilheteId, LiquidarRequest req, ClaimsPrincipal usuario, LiquidacaoService liquidacao, TimeProvider relogio) =>
        {
            if (req.Resultados is null || req.Resultados.Count == 0)
                return TypedResults.BadRequest(new ErroOrquestrador("informe o resultado de cada seleção (Won ou Lost)"));

            var resultados = new Dictionary<SelectionId, SettlementResult>();
            foreach (var (selecao, valor) in req.Resultados)
            {
                if (!Enum.TryParse<SettlementResult>(valor, ignoreCase: true, out var resultado) || !Enum.IsDefined(resultado))
                    return TypedResults.BadRequest(new ErroOrquestrador($"resultado inválido para {selecao}: use Won ou Lost"));
                resultados[new SelectionId(selecao)] = resultado;
            }

            try
            {
                // Com o ator do token, a liquidacao entra na trilha de auditoria (BilheteLiquidado).
                var agora = relogio.GetUtcNow();
                var r = liquidacao.LiquidarBilhete(bilheteId, resultados, req.LiquidadoEm ?? agora, usuario.Ator(), agora);
                return TypedResults.Ok(new LiquidacaoResposta(
                    r.BilheteId, r.Liquidou, r.Status.ToString(), r.PremioCreditado, r.LiquidadoEm));
            }
            catch (KeyNotFoundException)
            {
                return TypedResults.NotFound(new ErroOrquestrador("bilhete não encontrado"));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return TypedResults.BadRequest(new ErroOrquestrador(ex.Message));
            }
        }).WithTags("Bilhetes (dev)");
    }
}

/// <summary>
/// Corpo do POST /api/bilhetes/{id}/liquidar (dev): resultado por SelectionId ("Won" ou "Lost")
/// e, opcional, o instante da liquidacao (padrao: agora).
/// </summary>
public sealed record LiquidarRequest(Dictionary<string, string>? Resultados, DateTimeOffset? LiquidadoEm);

/// <summary>
/// Corpo do POST /api/apostas. ClienteId e IGNORADO: o cliente vem da claim do token. O campo fica
/// so por compatibilidade com quem ainda o envia.
/// </summary>
public sealed record ApostaRequest(
    string? RequestId,
    Guid ClienteId,
    string Tipo,
    decimal Valor,
    List<ApostaSelecaoRequest>? Selecoes);

public sealed record ApostaSelecaoRequest(string Evento, string Mercado, string Selecao, decimal Odd, long Versao = 0);
