using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Orquestrador;

/// <summary>
/// Cauda longa (escanteios, cartoes, props): a cada Liquidacao:ExternaIntervaloSegundos pega as selecoes
/// retidas (AguardandoManual, sem resultado) que a ILiquidacaoExternaPort atende e pede o veredito.
/// - won/lost/void/half_won/half_lost -> LiquidacaoService.AplicarResultadosExternos (premio:{bilhete}, auditoria);
/// - pendente ou ingradavel NAO final (awaiting_stats, stats_unavailable antes de 7 dias...) -> pergunta de novo,
///   no maximo 1x por minuto por selecao (regra do provedor);
/// - ingradavel FINAL -> gerente (alerta da liquidacao manual, com o motivo), uma vez so.
/// Estado no BANCO (bilhete_selecao.GradeEnviadoEm / EncaminhadaAoGerenteEm): depois de reiniciar, o intervalo de
/// reenvio continua valendo e a selecao entregue ao gerente nao gera 2o alerta nem volta ao grade.
/// Sem porta registrada (fonte != oddsapiio ou LiquidacaoExterna=false), o job nao faz nada.
/// </summary>
public sealed class LiquidacaoExterna : BackgroundService
{
    public const string Fonte = "odds-api.io /settlements/grade";
    public static readonly TimeSpan ReenvioMinimo = TimeSpan.FromMinutes(1);
    public const int LotePorPasso = 200;

    private readonly IServiceScopeFactory _escopos;
    private readonly TimeProvider _relogio;
    private readonly ILogger<LiquidacaoExterna> _log;
    private readonly LiquidacaoOpcoes _opcoes;

    public LiquidacaoExterna(
        IServiceScopeFactory escopos, TimeProvider relogio, ILogger<LiquidacaoExterna> log, IOptions<LiquidacaoOpcoes>? opcoes = null)
    {
        _escopos = escopos;
        _relogio = relogio;
        _log = log;
        _opcoes = opcoes?.Value ?? new LiquidacaoOpcoes();
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using (var escopo = _escopos.CreateScope())
            if (escopo.ServiceProvider.GetService<ILiquidacaoExternaPort>() is null)
                return;

        var intervalo = TimeSpan.FromSeconds(Math.Max(ReenvioMinimo.TotalSeconds, _opcoes.ExternaIntervaloSegundos));
        using var timer = new PeriodicTimer(intervalo, _relogio);
        try
        {
            do
                await PassoAsync(ct);
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>Um passo (publico para teste). Devolve quantas selecoes foram enviadas ao provedor.</summary>
    public async Task<int> PassoAsync(CancellationToken ct)
    {
        try
        {
            using var escopo = _escopos.CreateScope();
            var sp = escopo.ServiceProvider;
            if (sp.GetService<ILiquidacaoExternaPort>() is not { } porta) return 0;
            var db = sp.GetRequiredService<OrquestradorDbContext>();
            var liquidacao = sp.GetRequiredService<LiquidacaoService>();
            var agora = _relogio.GetUtcNow();

            // Filtro de data no cliente: o SQLite dos testes nao traduz comparacao de DateTimeOffset.
            var retidas = db.Set<BilheteSelecao>()
                .Where(s => s.AguardandoManual && s.Resultado == null && s.EncaminhadaAoGerenteEm == null)
                .OrderBy(s => s.Id)
                .AsEnumerable()
                .Where(s => s.GradeEnviadoEm is not { } ultimo || agora - ultimo >= ReenvioMinimo)
                .Select(s => (Selecao: s, Tipo: AvaliadorMercado.TipoEOpcao(s.FixtureId, s.MarketId, s.SelectionId)))
                .Where(x => porta.Atende(x.Selecao.FixtureId, x.Tipo.Tipo))
                .Take(LotePorPasso)
                .ToList();
            if (retidas.Count == 0) return 0;

            var pedido = retidas.Select(x => new SelecaoGradeExterna(
                x.Selecao.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), x.Selecao.FixtureId,
                x.Tipo.Tipo, x.Tipo.Opcao, x.Selecao.NomeMercado)).ToList();
            // Grava o envio ANTES de chamar: reinicio no meio nao reenvia antes de 1 min.
            foreach (var x in retidas) x.Selecao.RegistrarEnvioGrade(agora);
            db.SaveChanges();

            var grades = await porta.GradarAsync(pedido, ct);

            var vereditos = new Dictionary<long, SettlementResult>();
            foreach (var g in grades)
            {
                if (!long.TryParse(g.Ref, out var id)) continue;
                if (g.Resultado is { } r && r != SettlementResult.Pending)
                {
                    vereditos[id] = r;
                }
                else if (g.Ingradavel && g.Final)
                {
                    liquidacao.EncaminharAoGerente(id, $"liquidação externa sem veredito ({g.Motivo ?? "ungradeable"}): aguardando liquidação manual", agora);
                }
                else
                {
                    _log.LogDebug("Selecao {Selecao}: veredito externo ainda pendente ({Motivo}); nova tentativa em >= 1 min", id, g.Motivo);
                }
            }
            if (vereditos.Count > 0)
                liquidacao.AplicarResultadosExternos(vereditos, Fonte, agora);
            return pedido.Count;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Nada creditado em dobro se repetir (premio:{bilhete}); o proximo passo tenta de novo.
            _log.LogError(ex, "Falha na liquidacao externa");
            return 0;
        }
    }
}
