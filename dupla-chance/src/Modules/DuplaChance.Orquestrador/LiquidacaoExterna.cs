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
/// - ingradavel FINAL -> gerente (alerta da liquidacao manual, com o motivo), uma vez por processo.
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
    private readonly Dictionary<long, DateTimeOffset> _ultimoEnvio = new();
    private readonly HashSet<long> _comOGerente = new();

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

            var retidas = db.Set<BilheteSelecao>().AsNoTracking()
                .Where(s => s.AguardandoManual && s.Resultado == null)
                .OrderBy(s => s.Id)
                .AsEnumerable()
                .Where(s => !_comOGerente.Contains(s.Id)
                            && (!_ultimoEnvio.TryGetValue(s.Id, out var ultimo) || agora - ultimo >= ReenvioMinimo))
                .Select(s => (Selecao: s, Tipo: AvaliadorMercado.TipoEOpcao(s.FixtureId, s.MarketId, s.SelectionId)))
                .Where(x => porta.Atende(x.Selecao.FixtureId, x.Tipo.Tipo))
                .Take(LotePorPasso)
                .ToList();
            if (retidas.Count == 0) return 0;

            var pedido = retidas.Select(x => new SelecaoGradeExterna(
                x.Selecao.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), x.Selecao.FixtureId,
                x.Tipo.Tipo, x.Tipo.Opcao, x.Selecao.NomeMercado)).ToList();
            foreach (var x in retidas) _ultimoEnvio[x.Selecao.Id] = agora;

            var grades = await porta.GradarAsync(pedido, ct);

            var vereditos = new Dictionary<long, SettlementResult>();
            foreach (var g in grades)
            {
                if (!long.TryParse(g.Ref, out var id)) continue;
                if (g.Resultado is { } r && r != SettlementResult.Pending)
                {
                    vereditos[id] = r;
                    _ultimoEnvio.Remove(id);
                }
                else if (g.Ingradavel && g.Final)
                {
                    _comOGerente.Add(id);
                    _ultimoEnvio.Remove(id);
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
