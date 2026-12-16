using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DuplaChance.Ingestao;

/// <summary>
/// Job da fonte real: a cada Feed:IntervaloAtualizacao (padrao 4h, minimo 30 min; odds-api.io: Feed:OddsApiIo:IntervaloPreJogo,
/// minimo 1 min) atualiza o price
/// book. E a UNICA coisa que chama o provedor depois do seed; requisicao de usuario so le o book.
/// Falha nunca derruba a API: loga e tenta no proximo ciclo.
/// </summary>
internal sealed class AtualizacaoPeriodicaPrecos : BackgroundService
{
    public static readonly TimeSpan Padrao = TimeSpan.FromHours(4);
    public static readonly TimeSpan Minimo = TimeSpan.FromMinutes(30);

    private readonly AtualizadorPrecos _atualizador;
    private readonly TimeSpan _intervalo;
    private readonly TimeProvider _relogio;
    private readonly ILogger<AtualizacaoPeriodicaPrecos> _log;

    public AtualizacaoPeriodicaPrecos(
        AtualizadorPrecos atualizador, TimeSpan intervalo, TimeProvider relogio, ILogger<AtualizacaoPeriodicaPrecos> log,
        TimeSpan? minimo = null)
    {
        _atualizador = atualizador;
        // Minimo por fonte: 30 min nas de cota mensal (The Odds API, API-Football); a odds-api.io (cota por hora) passa 1 min.
        var piso = minimo ?? Minimo;
        _intervalo = intervalo < piso ? piso : intervalo;
        _relogio = relogio;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _log.LogInformation("Atualizacao de precos agendada a cada {Intervalo}", _intervalo);
        using var timer = new PeriodicTimer(_intervalo, _relogio);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                var r = await _atualizador.AtualizarPrecosAsync(ct);
                _log.LogInformation("Price book atualizado pela fonte {Fonte}: {Jogos} jogos, {Mercados} mercados, {Precos} precos",
                    r.Fonte, r.Jogos, r.Mercados, r.PrecosAplicados);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "Falha na atualizacao agendada de precos (fonte {Fonte}); o book segue com o ultimo lote",
                    _atualizador.Fonte);
            }
        }
    }
}
