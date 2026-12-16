using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DuplaChance.Ingestao;

public sealed record ResultadoAtualizacao(string Fonte, int Jogos, int Mercados, int PrecosAplicados, DateTimeOffset Em);

/// <summary>
/// Puxa do feed ativo e preenche o price book. Se a fonte que entregou mudou desde o ultimo lote
/// (fallback simulado -> real), o book e trocado inteiro em vez de mesclado. Uma atualizacao por vez.
/// </summary>
public sealed class AtualizadorPrecos
{
    private readonly IOddsFeedSource _fonte;
    private readonly PriceBook _book;
    private readonly TimeProvider _relogio;
    private readonly SemaphoreSlim _uma = new(1, 1);
    private string? _fonteDoBook;

    public AtualizadorPrecos(IOddsFeedSource fonte, PriceBook book, TimeProvider relogio)
    {
        _fonte = fonte;
        _book = book;
        _relogio = relogio;
    }

    public string Fonte => _fonte.Nome;

    public async Task<ResultadoAtualizacao> AtualizarPrecosAsync(CancellationToken ct = default)
    {
        await _uma.WaitAsync(ct);
        try
        {
            var lote = await _fonte.BuscarAsync(ct);
            var fonte = _fonte.Nome; // depois de buscar: com fallback, e quem entregou
            var agora = _relogio.GetUtcNow();
            var aplicados = _fonteDoBook is not null && _fonteDoBook != fonte
                ? _book.Substituir(lote, agora)
                : _fonte.LoteCompletoPorJogo
                    ? _book.Reconciliar(lote, agora) // mercado que parou de vir sai (jogo ausente do lote nao e tocado)
                    : _book.Atualizar(lote, agora);
            _fonteDoBook = fonte;
            return new ResultadoAtualizacao(fonte, lote.Jogos.Count, lote.Mercados.Count, aplicados, agora);
        }
        finally
        {
            _uma.Release();
        }
    }
}

/// <summary>
/// Seed inicial do price book no startup, antes de a API comecar a atender. Se o feed falhar, a
/// API sobe assim mesmo com o book vazio: toda aposta e recusada (na duvida, recusa).
/// </summary>
internal sealed class SeedInicialPrecos : IHostedService
{
    private readonly AtualizadorPrecos _atualizador;
    private readonly ILogger<SeedInicialPrecos> _log;

    public SeedInicialPrecos(AtualizadorPrecos atualizador, ILogger<SeedInicialPrecos> log)
    {
        _atualizador = atualizador;
        _log = log;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            var r = await _atualizador.AtualizarPrecosAsync(ct);
            _log.LogInformation("Price book semeado pela fonte {Fonte}: {Jogos} jogos, {Mercados} mercados, {Precos} precos",
                r.Fonte, r.Jogos, r.Mercados, r.PrecosAplicados);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "Falha no seed inicial do price book (fonte {Fonte}); apostas serao recusadas ate a proxima atualizacao",
                _atualizador.Fonte);
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
