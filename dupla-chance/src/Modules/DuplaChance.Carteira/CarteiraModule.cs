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

namespace DuplaChance.Carteira;

public sealed class CarteiraModule : IModule
{
    public string Nome => "Carteira";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<CarteiraDbContext>(o =>
        {
            // Dev sem Postgres: banco em memoria, perdido ao reiniciar. Nunca ligar fora de dev.
            if (config.GetValue<bool>("Banco:EmMemoria"))
                o.UseInMemoryDatabase("carteira");
            else
                o.UseNpgsql(config.GetConnectionString("Postgres"));
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<WalletService>();
        services.AddScoped<IWalletService>(sp => sp.GetRequiredService<WalletService>());
        services.AddScoped<FechamentoService>();
        services.AddScoped<IContaPort, ContaConsulta>();
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/carteira/status", () => Results.Ok(new { modulo = "Carteira", estado = "stub" }))
                 .WithTags("Carteira");

        // So em dev: liberar credito (gestao), ver saldo (dono ou gestao) e fechar semana (gestao).
        var ambiente = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
        if (!ambiente.IsDevelopment())
            return;

        endpoints.MapPost("/api/carteira/creditos", [Authorize(Roles = Perfis.Gestao)]
            Results<Ok<SaldoResposta>, BadRequest<ErroCarteira>> (LiberarCreditoRequest req, WalletService carteira) =>
        {
            if (req.Valor <= 0m)
                return TypedResults.BadRequest(new ErroCarteira("valor deve ser positivo"));

            var cliente = new ClientId(req.ClienteId);
            carteira.LiberarCredito(cliente, new Money(req.Valor), $"credito:{req.IdLiberacao ?? Guid.NewGuid().ToString("N")}");
            return TypedResults.Ok(new SaldoResposta(req.ClienteId, carteira.SaldoDisponivel(cliente).Amount));
        }).WithTags("Carteira (dev)");

        // Dono OU gestao: o Cliente so ve o proprio saldo (clientId da rota = clientId do token).
        endpoints.MapGet("/api/carteira/{clienteId:guid}/saldo",
            Results<Ok<SaldoResposta>, ForbidHttpResult> (Guid clienteId, ClaimsPrincipal usuario, IWalletService carteira)
                => usuario.PodeAcessarCliente(clienteId)
                    ? TypedResults.Ok(new SaldoResposta(clienteId, carteira.SaldoDisponivel(new ClientId(clienteId)).Amount))
                    : TypedResults.Forbid())
            .RequireAuthorization()
            .WithTags("Carteira (dev)");

        // Em producao o fechamento nao e chamado a mao: vira um job agendado (domingo 23:59 de
        // Brasilia, para todos os clientes), com o resultado acompanhado pelo gerente no back-office.
        endpoints.MapPost("/api/fechamento", [Authorize(Roles = Perfis.Gestao)]
            Results<Ok<FechamentoResposta>, BadRequest<ErroCarteira>> (FecharSemanaRequest req, FechamentoService fechamento, TimeProvider relogio) =>
        {
            // Sem datas, fecha o que existe ate agora. (O job de producao usa SemanaCorrente.)
            var agora = relogio.GetUtcNow();
            var cliente = new ClientId(req.ClienteId);
            var corte = req.Corte ?? agora;

            // Inicio padrao: corte - 7 dias, mas nunca antes do ultimo corte ja fechado. Com o corte
            // em "agora", cada chamada tem um corte diferente; sem isso, a janela de 7 dias contaria
            // de novo bilhetes ja fechados e pagaria (ou cobraria) duas vezes.
            var ultimoCorte = fechamento.UltimoCorteFechado(cliente);
            var inicio = req.InicioSemana
                ?? (ultimoCorte is { } u && u > corte.AddDays(-7) && u < corte ? u : corte.AddDays(-7));
            if (inicio >= corte)
                return TypedResults.BadRequest(new ErroCarteira("inicioSemana deve ser anterior ao corte"));

            var r = fechamento.FecharSemana(cliente, inicio, corte);
            return TypedResults.Ok(new FechamentoResposta(
                req.ClienteId,
                inicio,
                corte,
                corte > agora
                    ? "corte no futuro: o que acontecer até ele não entra, e este corte não pode ser fechado de novo"
                    : null,
                r.Fechou,
                r.ResultadoSemana,
                r.APagar,
                r.SomaAbertos,
                r.SaldoAposCorte,
                r.PendenciaCriada is { } p
                    ? new PendenciaResposta(p.Id, p.Valor, p.CriadaEm, p.Prazo, p.Status.ToString())
                    : null,
                r.NovoEstado.ToString()));
        }).WithTags("Carteira (dev)");
    }
}

/// <summary>
/// Corpo do POST /api/fechamento (dev). Sem Corte, o corte e agora. Sem InicioSemana, o inicio e
/// corte - 7 dias, ou o ultimo corte ja fechado do cliente, se for mais recente.
/// </summary>
public sealed record FecharSemanaRequest(Guid ClienteId, DateTimeOffset? InicioSemana, DateTimeOffset? Corte);

/// <summary>Corpo do POST /api/carteira/creditos (dev). IdLiberacao torna a chamada idempotente.</summary>
public sealed record LiberarCreditoRequest(Guid ClienteId, decimal Valor, string? IdLiberacao);
