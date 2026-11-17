using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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
        endpoints.MapPost("/api/apostas", (ApostaRequest req, IBetAcceptanceService servico) =>
        {
            if (!Enum.TryParse<BetType>(req.Tipo, ignoreCase: true, out var tipo) || !Enum.IsDefined(tipo))
                return Results.BadRequest(new { motivo = "tipo de aposta inválido (use Simples ou Multipla)" });
            if (req.Selecoes is null || req.Selecoes.Count == 0)
                return Results.BadRequest(new { motivo = "informe ao menos uma seleção" });

            var aposta = new BetSlipInput(
                new ClientId(req.ClienteId),
                tipo,
                req.Selecoes.Select(s => new BetSelectionInput(
                    new FixtureId(s.Evento), new MarketId(s.Mercado), new SelectionId(s.Selecao),
                    s.Odd, s.Versao)).ToList(),
                new Money(req.Valor),
                req.RequestId ?? "");

            var r = servico.Apostar(aposta);

            var corpo = new
            {
                status = r.Status.ToString(),
                bilheteId = r.BetId?.Value,
                oddTotal = r.OddTotal,
                premioPotencial = r.RetornoPossivel?.Amount,
                mesaDeRisco = r.Status == PlacementStatus.EnviadaParaDescarrego,
                motivo = r.Motivo,
            };
            return r.Status == PlacementStatus.Recusada ? Results.UnprocessableEntity(corpo) : Results.Ok(corpo);
        }).WithTags("Apostas");

        // ---- So em dev, sem autenticacao ----
        // Em producao a liquidacao nao e chamada a mao: vira o fluxo do gerente no back-office
        // (com autenticacao e auditoria) e a apuracao automatica pelos resultados do feed.
        var ambiente = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
        if (!ambiente.IsDevelopment())
            return;

        endpoints.MapGet("/api/bilhetes", (string? status, OrquestradorDbContext db) =>
        {
            var consulta = db.Bilhetes.AsNoTracking().Include(b => b.Selecoes).AsQueryable();
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<StatusBilhete>(status, ignoreCase: true, out var filtro) || !Enum.IsDefined(filtro))
                    return Results.BadRequest(new { motivo = "status inválido (use Aberto, Ganho ou Perdido)" });
                consulta = consulta.Where(b => b.Status == filtro);
            }

            return Results.Ok(consulta.ToList().OrderBy(b => b.CriadoEm).Select(b => new
            {
                id = b.Id,
                clienteId = b.ClientId,
                tipo = b.Tipo.ToString(),
                valor = b.Valor,
                oddTotal = b.OddTotal,
                premioPotencial = b.PremioPotencial,
                status = b.Status.ToString(),
                mesaDeRisco = b.MesaDeRisco,
                criadoEm = b.CriadoEm,
                liquidadoEm = b.LiquidadoEm,
                selecoes = b.Selecoes.Select(s => new
                {
                    selecao = s.SelectionId,
                    mercado = s.MarketId,
                    jogo = s.FixtureId,
                    odd = s.Odd,
                }),
            }));
        }).WithTags("Bilhetes (dev)");

        endpoints.MapPost("/api/bilhetes/{bilheteId:guid}/liquidar",
            (Guid bilheteId, LiquidarRequest req, LiquidacaoService liquidacao, TimeProvider relogio) =>
        {
            if (req.Resultados is null || req.Resultados.Count == 0)
                return Results.BadRequest(new { motivo = "informe o resultado de cada seleção (Won ou Lost)" });

            var resultados = new Dictionary<SelectionId, SettlementResult>();
            foreach (var (selecao, valor) in req.Resultados)
            {
                if (!Enum.TryParse<SettlementResult>(valor, ignoreCase: true, out var resultado) || !Enum.IsDefined(resultado))
                    return Results.BadRequest(new { motivo = $"resultado inválido para {selecao}: use Won ou Lost" });
                resultados[new SelectionId(selecao)] = resultado;
            }

            try
            {
                var r = liquidacao.LiquidarBilhete(bilheteId, resultados, req.LiquidadoEm ?? relogio.GetUtcNow());
                return Results.Ok(new
                {
                    bilheteId = r.BilheteId,
                    liquidou = r.Liquidou,
                    status = r.Status.ToString(),
                    premioCreditado = r.PremioCreditado,
                    liquidadoEm = r.LiquidadoEm,
                });
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { motivo = "bilhete não encontrado" });
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return Results.BadRequest(new { motivo = ex.Message });
            }
        }).WithTags("Bilhetes (dev)");
    }
}

/// <summary>
/// Corpo do POST /api/bilhetes/{id}/liquidar (dev): resultado por SelectionId ("Won" ou "Lost")
/// e, opcional, o instante da liquidacao (padrao: agora).
/// </summary>
public sealed record LiquidarRequest(Dictionary<string, string>? Resultados, DateTimeOffset? LiquidadoEm);

/// <summary>Corpo do POST /api/apostas.</summary>
public sealed record ApostaRequest(
    string? RequestId,
    Guid ClienteId,
    string Tipo,
    decimal Valor,
    List<ApostaSelecaoRequest>? Selecoes);

public sealed record ApostaSelecaoRequest(string Evento, string Mercado, string Selecao, decimal Odd, long Versao = 0);
