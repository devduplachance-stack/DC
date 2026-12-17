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
        services.AddScoped<BloqueioService>();
        services.AddScoped<CreditoService>();
        services.AddScoped<IContaPort, ContaConsulta>();
        // Jogo responsavel: autoexclusao e limites do proprio cliente; o aceite consulta pela porta.
        services.Configure<JogoResponsavelOpcoes>(config.GetSection(JogoResponsavelOpcoes.Secao));
        services.AddScoped<ControleJogoService>();
        services.AddScoped<IControleJogoPort>(sp => sp.GetRequiredService<ControleJogoService>());
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/carteira/status", () => Results.Ok(new { modulo = "Carteira", estado = "stub" }))
                 .WithTags("Carteira");

        // ---- Jogo responsavel (autosservico do cliente: sempre o dono do token) ----
        MapearJogoResponsavel(endpoints);

        // ---- Estado da conta e bloqueio manual (nao sao so de dev) ----

        // Dono OU gestao. O cliente ve que esta bloqueado e desde quando; o motivo e quem bloqueou
        // so vao para Gerente/Admin.
        endpoints.MapGet("/api/carteira/{clienteId:guid}/conta",
            Results<Ok<ContaResposta>, ForbidHttpResult> (Guid clienteId, ClaimsPrincipal usuario, BloqueioService bloqueios) =>
        {
            if (!usuario.PodeAcessarCliente(clienteId))
                return TypedResults.Forbid();

            var s = bloqueios.Situacao(clienteId);
            var gestao = usuario.EhGestao();
            var bloqueio = s.UltimoBloqueio is { } b ? BloqueioResposta.De(b, gestao) : null;
            return TypedResults.Ok(new ContaResposta(clienteId, s.Estado.ToString(), s.PodeApostar, bloqueio));
        })
            .RequireAuthorization()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .WithTags("Carteira");

        // So Gerente/Admin. Quem bloqueou vem do token; o instante, do relogio do servidor.
        endpoints.MapPost("/api/carteira/{clienteId:guid}/bloquear", [Authorize(Roles = Perfis.Gestao)]
            Results<Ok<ContaResposta>, BadRequest<ErroCarteira>, Conflict<ErroCarteira>, ForbidHttpResult>
            (Guid clienteId, MotivoRequest req, ClaimsPrincipal usuario, BloqueioService bloqueios, TimeProvider relogio) =>
                usuario.Ator() is { } quem
                    ? Responder(clienteId, bloqueios.Bloquear(clienteId, req.Motivo, quem, relogio.GetUtcNow()), bloqueios)
                    : TypedResults.Forbid())
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .WithTags("Carteira");

        // So Gerente/Admin: Bloqueada -> Ativa. Motivo opcional.
        endpoints.MapPost("/api/carteira/{clienteId:guid}/desbloquear", [Authorize(Roles = Perfis.Gestao)]
            Results<Ok<ContaResposta>, BadRequest<ErroCarteira>, Conflict<ErroCarteira>, ForbidHttpResult>
            (Guid clienteId, MotivoRequest? req, ClaimsPrincipal usuario, BloqueioService bloqueios, TimeProvider relogio) =>
                usuario.Ator() is { } quem
                    ? Responder(clienteId, bloqueios.Desbloquear(clienteId, req?.Motivo, quem, relogio.GetUtcNow()), bloqueios)
                    : TypedResults.Forbid())
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .WithTags("Carteira");

        // So Gerente/Admin: registra o Pix da pendencia (Pendente -> Ativa) e audita PendenciaQuitada.
        // "agora" (instante do pagamento) so e aceito em Development: em producao seria um jeito de
        // antedatar o pagamento e escapar do prazo de 72h.
        endpoints.MapPost("/api/carteira/{clienteId:guid}/quitar-pendencia", [Authorize(Roles = Perfis.Gestao)]
            Results<Ok<QuitacaoResposta>, BadRequest<ErroCarteira>, Conflict<ErroCarteira>, ForbidHttpResult>
            (Guid clienteId, QuitarPendenciaRequest? req, ClaimsPrincipal usuario, FechamentoService fechamento,
             TimeProvider relogio, IHostEnvironment ambiente) =>
        {
            if (usuario.Ator() is not { } ator)
                return TypedResults.Forbid();
            if (req?.Agora is not null && !ambiente.IsDevelopment())
                return TypedResults.BadRequest(new ErroCarteira("'agora' só é aceito em desenvolvimento"));

            var real = relogio.GetUtcNow();
            var pagamentoEm = req?.Agora ?? real;
            var r = fechamento.QuitarPendencia(new ClientId(clienteId), ator, pagamentoEm, auditadoEm: real);
            return r.Sucesso
                ? TypedResults.Ok(new QuitacaoResposta(clienteId, r.Estado.ToString(), r.ValorQuitado, r.PendenciasQuitadas, pagamentoEm))
                : TypedResults.Conflict(new ErroCarteira(r.Erro!, CodigosErro.Conflito));
        })
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .WithTags("Carteira");

        // Credito (gestao) e saldo (dono ou gestao): funcionalidade real, em todos os ambientes.
        endpoints.MapPost("/api/carteira/creditos", [Authorize(Roles = Perfis.Gestao)]
            Results<Ok<SaldoResposta>, BadRequest<ErroCarteira>, ForbidHttpResult>
            (LiberarCreditoRequest req, ClaimsPrincipal usuario, CreditoService creditos, WalletService carteira, TimeProvider relogio) =>
        {
            if (req.Valor <= 0m)
                return TypedResults.BadRequest(new ErroCarteira("valor deve ser positivo"));
            if (usuario.Ator() is not { } ator)
                return TypedResults.Forbid();

            // Credita e audita (CreditoLiberado) so se essa liberacao ainda nao existia.
            creditos.Liberar(req.ClienteId, req.Valor, req.IdLiberacao ?? Guid.NewGuid().ToString("N"), ator, relogio.GetUtcNow());
            return TypedResults.Ok(new SaldoResposta(req.ClienteId, carteira.SaldoDisponivel(new ClientId(req.ClienteId)).Amount));
        })
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .WithTags("Carteira");

        // Dono OU gestao: o Cliente so ve o proprio saldo (clientId da rota = clientId do token).
        endpoints.MapGet("/api/carteira/{clienteId:guid}/saldo",
            Results<Ok<SaldoResposta>, ForbidHttpResult> (Guid clienteId, ClaimsPrincipal usuario, IWalletService carteira)
                => usuario.PodeAcessarCliente(clienteId)
                    ? TypedResults.Ok(new SaldoResposta(clienteId, carteira.SaldoDisponivel(new ClientId(clienteId)).Amount))
                    : TypedResults.Forbid())
            .RequireAuthorization()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("Carteira");

        // Extrato (dono OU gestao), do mais recente ao mais antigo. Premio e aposta devolvida sao tipos
        // separados: o reembolso nao aparece como premio.
        endpoints.MapGet("/api/carteira/{clienteId:guid}/extrato",
            Results<Ok<List<LancamentoResposta>>, ForbidHttpResult> (Guid clienteId, int? limite, ClaimsPrincipal usuario, CarteiraDbContext db) =>
        {
            if (!usuario.PodeAcessarCliente(clienteId))
                return TypedResults.Forbid();
            var lancamentos = db.Lancamentos.AsNoTracking()
                .Where(x => x.ClientId == clienteId)
                .OrderByDescending(x => x.Id)
                .Take(Math.Clamp(limite ?? 50, 1, 200))
                .ToList();
            return TypedResults.Ok(lancamentos.Select(x => new LancamentoResposta(
                x.Id, x.Tipo.ToString(), x.Valor, x.CriadoEm, BilheteDaChave(x.IdempotencyKey))).ToList());
        })
            .RequireAuthorization()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("Carteira");

        // ---- So em Development ----
        // Fechamento e vencimento de pendencias viram JOBS AGENDADOS em producao (por isso auditam com
        // o ator Sistema). Aqui ficam como gatilhos manuais, para testar o ciclo sem esperar o relogio.
        var ambiente = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
        if (!ambiente.IsDevelopment())
            return;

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

            // Auditado com o ator Sistema: em producao isto e um job, nao uma acao de usuario.
            var r = fechamento.FecharSemana(cliente, inicio, corte, auditadoEm: agora);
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
                r.NovoEstado.ToString(),
                r.ResultadoCasa));
        }).WithTags("Carteira (dev)");

        // So em dev: dispara o vencimento de pendencias, o que em producao e um job agendado (por isso
        // a auditoria registra o ator Sistema, nao quem chamou). "agora" opcional simula a passagem
        // das 72h do prazo; sem ele, o relogio do servidor.
        endpoints.MapPost("/api/fechamento/vencer-pendencias", [Authorize(Roles = Perfis.Gestao)]
            Ok<VencimentoResposta> (VencerPendenciasRequest? req, FechamentoService fechamento, TimeProvider relogio) =>
        {
            var agora = req?.Agora ?? relogio.GetUtcNow();
            return TypedResults.Ok(new VencimentoResposta(agora, fechamento.VencerPendencias(agora)));
        })
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .WithTags("Carteira (dev)");
    }

    /// <summary>Sucesso: estado novo (com o bloqueio, para a gestao). Motivo faltando: 400. Transicao invalida: 409.</summary>
    private static Results<Ok<ContaResposta>, BadRequest<ErroCarteira>, Conflict<ErroCarteira>, ForbidHttpResult> Responder(
        Guid clienteId, ResultadoBloqueio r, BloqueioService bloqueios)
    {
        if (r.Recusa is MotivoRecusaBloqueio.MotivoObrigatorio)
            return TypedResults.BadRequest(new ErroCarteira(r.Mensagem!));
        if (r.Recusa is MotivoRecusaBloqueio.TransicaoInvalida)
            return TypedResults.Conflict(new ErroCarteira(r.Mensagem!, CodigosErro.Conflito));

        var s = bloqueios.Situacao(clienteId);
        var bloqueio = s.UltimoBloqueio is { } b ? BloqueioResposta.De(b, gestao: true) : null;
        return TypedResults.Ok(new ContaResposta(clienteId, s.Estado.ToString(), s.PodeApostar, bloqueio));
    }

    /// <summary>Bilhete das chaves "aposta:{id}" e "premio:{id}" (o retorno, premio ou devolucao); senao null.</summary>
    private static Guid? BilheteDaChave(string chave)
    {
        foreach (var prefixo in new[] { "aposta:", "premio:" })
            if (chave.StartsWith(prefixo, StringComparison.Ordinal) && Guid.TryParse(chave[prefixo.Length..], out var id))
                return id;
        return null;
    }

    private static void MapearJogoResponsavel(IEndpointRouteBuilder endpoints)
    {
        var grupo = endpoints.MapGroup("/api/carteira/jogo-responsavel")
            .RequireAuthorization(new AuthorizeAttribute { Roles = Perfis.Cliente })
            .WithTags("Jogo responsavel");

        grupo.MapGet("", Results<Ok<JogoResponsavelResposta>, ForbidHttpResult>
            (ClaimsPrincipal usuario, ControleJogoService controles, IPerdaClientePort perdas, TimeProvider relogio) =>
        {
            if (usuario.ClientIdDoToken() is not { } cliente) return TypedResults.Forbid();
            return TypedResults.Ok(Resposta(controles.Ler(cliente), cliente, perdas, relogio.GetUtcNow()));
        });

        grupo.MapPut("/limites", Results<Ok<JogoResponsavelResposta>, BadRequest<ErroCarteira>, ForbidHttpResult>
            (LimitesJogoRequest req, ClaimsPrincipal usuario, ControleJogoService controles, IPerdaClientePort perdas, TimeProvider relogio) =>
        {
            if (usuario.ClientIdDoToken() is not { } cliente) return TypedResults.Forbid();
            var agora = relogio.GetUtcNow();
            try
            {
                var c = controles.DefinirLimites(cliente, req.LimitePorAposta, req.LimitePerda, req.PeriodoPerdaDias ?? ControleJogo.PeriodoPerdaPadraoDias, agora);
                return TypedResults.Ok(Resposta(c, cliente, perdas, agora));
            }
            catch (ArgumentException ex)
            {
                return TypedResults.BadRequest(new ErroCarteira(ex.Message));
            }
        });

        grupo.MapPost("/autoexclusao", Results<Ok<JogoResponsavelResposta>, BadRequest<ErroCarteira>, ForbidHttpResult>
            (AutoexclusaoRequest req, ClaimsPrincipal usuario, ControleJogoService controles, IPerdaClientePort perdas, TimeProvider relogio) =>
        {
            if (usuario.ClientIdDoToken() is not { } cliente) return TypedResults.Forbid();
            var agora = relogio.GetUtcNow();
            try
            {
                return TypedResults.Ok(Resposta(controles.Autoexcluir(cliente, req.Dias, agora), cliente, perdas, agora));
            }
            catch (ArgumentException ex)
            {
                return TypedResults.BadRequest(new ErroCarteira(ex.Message));
            }
        });
    }

    private static JogoResponsavelResposta Resposta(ControleJogo? c, Guid cliente, IPerdaClientePort perdas, DateTimeOffset agora)
    {
        var (porAposta, perda, periodo) = c?.Efetivos(agora) ?? (null, null, ControleJogo.PeriodoPerdaPadraoDias);
        var perdaNoPeriodo = perdas.PerdaLiquida(new ClientId(cliente), agora.AddDays(-periodo)).Amount;
        LimitesPendentesResposta? pendente = c is { PendenteVigoraEm: { } vigora } && vigora > agora
            ? new LimitesPendentesResposta(
                c.PendentePorAposta is > 0 ? c.PendentePorAposta : null, c.PendentePorAposta == 0,
                c.PendentePerda is > 0 ? c.PendentePerda : null, c.PendentePerda == 0,
                c.PendentePerda is null ? null : c.PendentePeriodoPerdaDias, vigora)
            : null;
        return new JogoResponsavelResposta(
            c?.Autoexcluido(agora) ?? false, c?.Autoexcluido(agora) == true ? c.AutoexcluidoAte : null,
            porAposta, perda, periodo, perdaNoPeriodo,
            perda is { } l ? Math.Max(0, l - Math.Max(0, perdaNoPeriodo)) : null, pendente);
    }
}

/// <summary>
/// Corpo do POST /api/fechamento (dev). Sem Corte, o corte e agora. Sem InicioSemana, o inicio e
/// corte - 7 dias, ou o ultimo corte ja fechado do cliente, se for mais recente.
/// </summary>
public sealed record FecharSemanaRequest(Guid ClienteId, DateTimeOffset? InicioSemana, DateTimeOffset? Corte);

/// <summary>Corpo do POST /api/carteira/{clienteId}/quitar-pendencia. Agora: instante do pagamento (so em dev).</summary>
public sealed record QuitarPendenciaRequest(DateTimeOffset? Agora);

/// <summary>Pendencia quitada: estado da conta depois (Ativa), quanto foi quitado e quando.</summary>
public sealed record QuitacaoResposta(Guid ClienteId, string Estado, decimal ValorQuitado, int PendenciasQuitadas, DateTimeOffset QuitadaEm);

/// <summary>Corpo do POST /api/fechamento/vencer-pendencias (dev). Agora: instante simulado (padrao: o do servidor).</summary>
public sealed record VencerPendenciasRequest(DateTimeOffset? Agora);

/// <summary>Quantas pendencias venceram (as contas afetadas foram bloqueadas, com o ator Sistema).</summary>
public sealed record VencimentoResposta(DateTimeOffset Agora, int PendenciasVencidas);

/// <summary>Corpo do POST /api/carteira/creditos (dev). IdLiberacao torna a chamada idempotente.</summary>
public sealed record LiberarCreditoRequest(Guid ClienteId, decimal Valor, string? IdLiberacao);
