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
        services.Configure<AceiteOpcoes>(config.GetSection(AceiteOpcoes.Secao));
        // Rate limit dos envios de aposta, por usuario (fallback IP); limites na secao LimiteApostas.
        services.Configure<OpcoesLimiteApostas>(config.GetSection(OpcoesLimiteApostas.Secao));
        services.AddRateLimiter(o => o.AddPolicy<string, LimiteApostas>(LimiteApostas.Politica));
        services.TryAddSingleton<IEsperaAceiteAoVivo, EsperaAceiteAoVivo>();
        services.AddScoped<IBetAcceptanceService, BetAcceptanceService>();
        services.AddScoped<LiquidacaoService>();
        // Cashout: cotacao pelas odds atuais e execucao na mesma trava da liquidacao.
        services.Configure<CashoutOpcoes>(config.GetSection(CashoutOpcoes.Secao));
        services.AddScoped<CashoutService>();
        services.AddScoped<RelatorioPrecificacao>();
        // Liquidacao automatica: fim de jogo (IFonteResultado, da Ingestao) -> LiquidarJogo, um de cada vez.
        // Mercados novos (ex.: tenis) entram registrando outro IAvaliadorMercado.
        services.Configure<LiquidacaoOpcoes>(config.GetSection(LiquidacaoOpcoes.Secao));
        services.TryAddSingleton<TravaLiquidacao>();
        services.TryAddSingleton<BarramentoBilhetes>();
        services.TryAddSingleton(sp => new AvaliadorMercado(sp.GetServices<IAvaliadorMercado>()));
        services.AddHostedService<LiquidacaoAutomatica>();
        // Cauda longa (escanteios/cartoes/props) por um provedor externo: so age se a Ingestao registrar a porta.
        services.AddHostedService<LiquidacaoExterna>();
        // CLV duravel: grava o fechamento (ultimo preco pre-jogo) no banco quando o jogo comeca.
        services.AddHostedService<CapturaFechamentoClv>();
        services.AddScoped<IBilheteConsulta, BilheteConsulta>();
        services.AddScoped<IPerdaClientePort, BilheteConsulta>();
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
                return TypedResults.BadRequest(new ErroOrquestrador("tipo de aposta inválido (use Simples, Multipla ou CriarAposta)"));
            if (req.Selecoes is null || req.Selecoes.Count == 0)
                return TypedResults.BadRequest(new ErroOrquestrador("informe ao menos uma seleção"));

            var aposta = new BetSlipInput(
                new ClientId(clienteId),
                tipo,
                req.Selecoes.Select(s => new BetSelectionInput(
                    new FixtureId(s.Evento), new MarketId(s.Mercado), new SelectionId(s.Selecao),
                    s.Odd, s.Versao, string.IsNullOrWhiteSpace(s.Bloco) ? null : s.Bloco, s.OddBloco)).ToList(),
                new Money(req.Valor),
                req.RequestId ?? "",
                req.OddCombinada,
                string.IsNullOrWhiteSpace(req.Turbinada) ? null : req.Turbinada.Trim());

            var r = servico.Apostar(aposta);

            var corpo = new ApostaResposta(
                r.Status.ToString(),
                r.BetId?.Value,
                r.OddTotal,
                r.RetornoPossivel?.Amount,
                r.Status == PlacementStatus.EnviadaParaDescarrego,
                r.Motivo);
            return r.Status == PlacementStatus.Recusada ? TypedResults.UnprocessableEntity(corpo) : TypedResults.Ok(corpo);
        })
            .RequireRateLimiting(LimiteApostas.Politica) // 429 por usuario (ou IP) acima de LimiteApostas
            .WithTags("Apostas");

        // Bilhetes (dono ou gestao) e liquidacao pelo gerente (auditada): em todos os ambientes. A
        // apuracao automatica pelos resultados do feed entra depois, ao lado desta liquidacao manual.
        var ambiente = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();

        // Gerente/Admin: qualquer cliente (clienteId opcional). Cliente: so os proprios, qualquer que
        // seja o clienteId pedido. Filtros opcionais: status e periodo pela data da aposta (CriadoEm em [de, ate)).
        endpoints.MapGet("/api/bilhetes",
            Results<Ok<List<BilheteResposta>>, BadRequest<ErroOrquestrador>, ForbidHttpResult>
            (string? status, Guid? clienteId, DateTimeOffset? de, DateTimeOffset? ate, ClaimsPrincipal usuario, OrquestradorDbContext db) =>
        {
            if (de is { } d0 && ate is { } a0 && a0 <= d0)
                return TypedResults.BadRequest(new ErroOrquestrador("período inválido: 'ate' deve ser depois de 'de'"));
            var acesso = usuario.FiltroDeCliente(clienteId);
            if (!acesso.Permitido)
                return TypedResults.Forbid();

            var consulta = db.Bilhetes.AsNoTracking().Include(b => b.Selecoes).AsQueryable();
            if (acesso.ClienteId is { } cliente)
                consulta = consulta.Where(b => b.ClientId == cliente);
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<StatusBilhete>(status, ignoreCase: true, out var filtro) || !Enum.IsDefined(filtro))
                    return TypedResults.BadRequest(new ErroOrquestrador("status inválido (use Aberto, Ganho, Perdido, Devolvido ou Cashout)"));
                consulta = consulta.Where(b => b.Status == filtro);
            }
            if (de is { } inicio)
            {
                var desde = inicio.ToUniversalTime();
                consulta = consulta.Where(b => b.CriadoEm >= desde);
            }
            if (ate is { } fim)
            {
                var antes = fim.ToUniversalTime();
                consulta = consulta.Where(b => b.CriadoEm < antes);
            }

            var bilhetes = consulta.ToList();
            // Fim fora do normal (Cancelado/Abandonado/Desistencia) dos jogos destes bilhetes: explica o desfecho.
            var jogos = bilhetes.SelectMany(b => b.Selecoes.Select(s => s.FixtureId)).Distinct().ToList();
            var encerramentos = db.ResultadosJogo.AsNoTracking()
                .Where(r => jogos.Contains(r.JogoId) && r.Status != StatusEncerramento.Encerrado)
                .Select(r => new { r.JogoId, r.Status }).ToList()
                .ToDictionary(r => r.JogoId, r => r.Status.ToString());
            return TypedResults.Ok(bilhetes.OrderBy(b => b.CriadoEm).Select(b => new BilheteResposta(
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
                b.Selecoes.Select(s => new BilheteSelecaoResposta(
                    s.SelectionId, s.MarketId, s.FixtureId, s.Odd, s.Resultado?.ToString(), s.PlacarCasa, s.PlacarFora,
                    s.Mandante, s.Visitante, s.Competicao, s.NomeMercado, s.RotuloSelecao, s.Linha, s.AguardandoManual,
                    s.Resultado is null ? null : encerramentos.GetValueOrDefault(s.FixtureId), s.PernaSameGame, s.OddPerna)).ToList(),
                b.ValorPago))
                .ToList());
        })
            .RequireAuthorization()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("Bilhetes");

        // Cashout: so o DONO (Cliente) cota e encerra; bilhete de outro cliente = 404 (nao revela que existe).
        endpoints.MapGet("/api/bilhetes/{bilheteId:guid}/cashout", [Authorize(Roles = Perfis.Cliente)]
            Results<Ok<CashoutResposta>, NotFound<ErroOrquestrador>, ForbidHttpResult>
            (Guid bilheteId, ClaimsPrincipal usuario, CashoutService cashout) =>
        {
            if (usuario.ClientIdDoToken() is not { } clienteId) return TypedResults.Forbid();
            return cashout.Cotar(bilheteId, clienteId) is { } c
                ? TypedResults.Ok(CashoutResposta.De(c))
                : TypedResults.NotFound(new ErroOrquestrador("bilhete não encontrado", CodigosErro.NaoEncontrado));
        }).WithTags("Bilhetes");

        endpoints.MapPost("/api/bilhetes/{bilheteId:guid}/cashout", [Authorize(Roles = Perfis.Cliente)]
            Results<Ok<CashoutExecutadoResposta>, UnprocessableEntity<CashoutRecusadoResposta>, NotFound<ErroOrquestrador>, BadRequest<ErroOrquestrador>, ForbidHttpResult>
            (Guid bilheteId, CashoutRequest req, ClaimsPrincipal usuario, CashoutService cashout, IWalletService carteira) =>
        {
            if (usuario.ClientIdDoToken() is not { } clienteId) return TypedResults.Forbid();
            if (req.Valor <= 0) return TypedResults.BadRequest(new ErroOrquestrador("informe o valor de cashout que você viu"));
            if (cashout.Executar(bilheteId, clienteId, req.Valor, req.Versao, usuario.Ator()) is not { } r)
                return TypedResults.NotFound(new ErroOrquestrador("bilhete não encontrado", CodigosErro.NaoEncontrado));
            if (!r.Executado)
                return TypedResults.UnprocessableEntity(new CashoutRecusadoResposta(r.Motivo ?? CashoutService.MotivoValorMudou,
                    r.NovaCotacao is { } n ? CashoutResposta.De(n) : null));
            return TypedResults.Ok(new CashoutExecutadoResposta(bilheteId, StatusBilhete.Cashout.ToString(), r.ValorPago!.Value,
                carteira.SaldoDisponivel(new ClientId(clienteId)).Amount));
        })
            .RequireRateLimiting(LimiteApostas.Politica)
            .WithTags("Bilhetes");

        // Push das liquidacoes do proprio cliente (status, retorno, saldo). Bearer no cabecalho (fetch).
        endpoints.MapGet("/api/bilhetes/stream", [Authorize(Roles = Perfis.Cliente)]
            async (HttpContext http, ClaimsPrincipal usuario, BarramentoBilhetes barramento) =>
        {
            if (usuario.ClientIdDoToken() is not { } clienteId)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await StreamBilhetes.Servir(http, clienteId, barramento);
        }).ExcludeFromDescription();

        // Precificacao (so gestao): hold teorico x GGR real e CLV por mercado e por liga, nos bilhetes criados no
        // periodo [de, ate) (padrao: ultimos 30 dias).
        endpoints.MapGet("/api/backoffice/precificacao/relatorio", [Authorize(Roles = Perfis.Gestao)]
            Ok<RelatorioPrecificacaoResposta> (DateTimeOffset? de, DateTimeOffset? ate, RelatorioPrecificacao relatorio, TimeProvider relogio) =>
        {
            var fim = ate ?? relogio.GetUtcNow();
            return TypedResults.Ok(relatorio.Gerar(de ?? fim.AddDays(-30), fim));
        }).WithTags("BackOffice");

        endpoints.MapPost("/api/bilhetes/{bilheteId:guid}/liquidar", [Authorize(Roles = Perfis.Gestao)]
            Results<Ok<LiquidacaoResposta>, NotFound<ErroOrquestrador>, BadRequest<ErroOrquestrador>>
            (Guid bilheteId, LiquidarRequest req, ClaimsPrincipal usuario, LiquidacaoService liquidacao, TimeProvider relogio) =>
        {
            if (req.Resultados is null || req.Resultados.Count == 0)
                return TypedResults.BadRequest(new ErroOrquestrador("informe o resultado de cada seleção (Won, Lost, Void, HalfWon ou HalfLost)"));
            // liquidadoEm retroativo so em dev: em producao jogaria o resultado numa semana ja fechada.
            if (req.LiquidadoEm is not null && !ambiente.IsDevelopment())
                return TypedResults.BadRequest(new ErroOrquestrador("'liquidadoEm' só é aceito em desenvolvimento"));

            var resultados = new Dictionary<SelectionId, SettlementResult>();
            foreach (var (selecao, valor) in req.Resultados)
            {
                if (!Enum.TryParse<SettlementResult>(valor, ignoreCase: true, out var resultado) || !Enum.IsDefined(resultado))
                    return TypedResults.BadRequest(new ErroOrquestrador($"resultado inválido para {selecao}: use Won, Lost, Void, HalfWon ou HalfLost"));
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
                return TypedResults.NotFound(new ErroOrquestrador("bilhete não encontrado", CodigosErro.NaoEncontrado));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return TypedResults.BadRequest(new ErroOrquestrador(ex.Message));
            }
        })
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .WithTags("Bilhetes");
    }
}

/// <summary>
/// Corpo do POST /api/bilhetes/{id}/liquidar: resultado por SelectionId ("Won", "Lost", "Void", "HalfWon"
/// ou "HalfLost"; perna ja apurada pelo placar final fica como esta) e, so em
/// Development, o instante da liquidacao (padrao: agora).
/// </summary>
/// <summary>Corpo do POST /api/bilhetes/{id}/cashout: o valor (e a versao) da cotacao que o cliente viu.</summary>
public sealed record CashoutRequest(decimal Valor, string? Versao);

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
    List<ApostaSelecaoRequest>? Selecoes,
    decimal? OddCombinada = null, // Criar Aposta: a odd combinada que o cliente viu (a casa confere)
    string? Turbinada = null);    // Odds Turbinadas: id da oferta (a casa honra a odd turbinada se a oferta segue vigente)

/// <param name="Bloco">
/// Aditivo: chave do bloco same-game ("Criar aposta" ligado) a que a selecao pertence. Selecoes com a mesma chave
/// formam UMA perna, precificada por correlacao; sem chave, a selecao e uma perna simples.
/// </param>
/// <param name="OddBloco">Aditivo: odd combinada do bloco que o cliente viu (a mesma em todas as selecoes do bloco).</param>
public sealed record ApostaSelecaoRequest(string Evento, string Mercado, string Selecao, decimal Odd, long Versao = 0,
    string? Bloco = null, decimal? OddBloco = null);
