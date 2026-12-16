using Microsoft.Extensions.Logging;

namespace DuplaChance.Ingestao;

/// <summary>
/// Fonte ativa com Feed:Fonte=apifootball|theoddsapi. Tenta a fonte real; se nao der (sem chave, cota baixa,
/// HTTP/JSON com erro, timeout), nunca derruba a API:
/// - se a fonte real ainda nao entregou nada neste processo: cai no FeedSimulado (log de aviso) —
///   desligavel com Feed:FallbackSimulado=false;
/// - se ja entregou: lanca, e o book segue com o ultimo lote real (o cache), em vez de misturar
///   jogos simulados com reais. Quem chama (seed / job) loga e tenta na proxima.
/// O Nome reflete a fonte que entregou o ultimo lote ("api-football" ou "simulado").
/// </summary>
public sealed class FonteOddsComFallback : IOddsFeedSource
{
    private readonly IOddsFeedSource _real;
    private readonly IOddsFeedSource _simulado;
    private readonly bool _fallbackSimulado;
    private readonly ILogger<FonteOddsComFallback> _log;
    private readonly SemaphoreSlim _uma = new(1, 1);
    private volatile string _nome;
    private bool _realJaEntregou;

    public FonteOddsComFallback(
        IOddsFeedSource real, IOddsFeedSource simulado, bool fallbackSimulado, ILogger<FonteOddsComFallback> log)
    {
        _real = real;
        _simulado = simulado;
        _fallbackSimulado = fallbackSimulado;
        _log = log;
        _nome = real.Nome;
    }

    public string Nome => _nome;

    // Vale o de quem entregou o ultimo lote.
    public bool LoteCompletoPorJogo => _nome == _real.Nome ? _real.LoteCompletoPorJogo : _simulado.LoteCompletoPorJogo;

    public async Task<LoteOdds> BuscarAsync(CancellationToken ct = default)
    {
        await _uma.WaitAsync(ct);
        try
        {
            try
            {
                var lote = await _real.BuscarAsync(ct);
                _realJaEntregou = true;
                _nome = _real.Nome;
                return lote;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                var motivo = ex is FonteIndisponivelException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
                if (_realJaEntregou || !_fallbackSimulado)
                {
                    _log.LogError(ex, "Feed {Real} indisponivel ({Motivo}); o price book mantem o ultimo lote", _real.Nome, motivo);
                    throw;
                }

                _log.LogWarning("Feed {Real} indisponivel ({Motivo}); FALLBACK para o feed {Simulado}",
                    _real.Nome, motivo, _simulado.Nome);
                var lote = await _simulado.BuscarAsync(ct);
                _nome = _simulado.Nome;
                return lote;
            }
        }
        finally
        {
            _uma.Release();
        }
    }
}
