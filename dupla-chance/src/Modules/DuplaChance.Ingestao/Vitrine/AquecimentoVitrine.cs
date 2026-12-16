using DuplaChance.Ingestao.Escudos;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.Vitrine;

/// <summary>
/// Pre-aquecimento dos caches da vitrine no startup, logo depois do seed do book (registrado depois do
/// SeedInicialPrecos): catalogo (/esportes, /ligas, /esporte/{e}, busca, destaque), a lista do /precos e as
/// turbinadas/sugeridas. Depois, refaz em segundo plano a cada ciclo do feed (PriceBook.Mudou) e a cada escudo novo.
/// Nenhuma request de usuario constroi cache a frio: as turbinadas/sugeridas (o modelo, caro) saem sempre do ultimo
/// retrato; o catalogo e o /precos (baratos) saem do retrato do ciclo atual, ja montado aqui logo depois do lote.
///
/// O primeiro aquecimento roda em segundo plano, mas o startup espera por ele ate Vitrine:AquecimentoInicialMaximoSegundos:
/// a porta so abre (e o Render so manda trafego) com o cache pronto. Passou do prazo: a API sobe e o aquecimento termina
/// em segundo plano (uma request que chegue antes espera o mesmo calculo, nao comeca outro).
/// </summary>
public sealed class AquecimentoVitrine : IHostedService
{
    private readonly PriceBook _book;
    private readonly CatalogoVitrine _catalogo;
    private readonly PrecosPublicados _precos;
    private readonly MontadorTurbinadas _montador;
    private readonly EscudosConhecidos _escudos;
    private readonly VitrineOpcoes _opcoes;
    private readonly ILogger<AquecimentoVitrine> _log;
    private int _pendente;

    public AquecimentoVitrine(PriceBook book, CatalogoVitrine catalogo, PrecosPublicados precos, MontadorTurbinadas montador,
        EscudosConhecidos escudos, IOptions<VitrineOpcoes> opcoes, ILogger<AquecimentoVitrine> log)
    {
        _book = book;
        _catalogo = catalogo;
        _precos = precos;
        // Resolver o montador aqui ja o constroi no startup: com aquecer=true ele se inscreve no ciclo do book e
        // refaz as turbinadas/sugeridas sozinho (com o intervalo minimo do ao vivo).
        _montador = montador;
        _escudos = escudos;
        _opcoes = opcoes.Value;
        _log = log;
    }

    /// <summary>Terminou o primeiro aquecimento (diagnostico e testes).</summary>
    public Task Inicial { get; private set; } = Task.CompletedTask;

    public async Task StartAsync(CancellationToken ct)
    {
        _book.Mudou += _ => Agendar();
        _escudos.Novo += Agendar;

        var inicio = DateTimeOffset.UtcNow;
        Inicial = Task.Run(() =>
        {
            AquecerCatalogoEPrecos();
            _montador.PreAquecer();
            _log.LogInformation("Vitrine pre-aquecida em {Ms} ms: {Jogos} jogos, {Turbinadas} turbinadas",
                (long)(DateTimeOffset.UtcNow - inicio).TotalMilliseconds, _precos.Jogos().Count, _montador.Vigentes().Count);
        }, CancellationToken.None);

        var prazo = TimeSpan.FromSeconds(Math.Max(0, _opcoes.AquecimentoInicialMaximoSegundos));
        if (await Task.WhenAny(Inicial, Task.Delay(prazo, ct)) != Inicial)
            _log.LogWarning("Vitrine: pre-aquecimento passou de {Prazo}s; a API sobe e ele termina em segundo plano", prazo.TotalSeconds);
        else if (Inicial.IsFaulted)
            _log.LogError(Inicial.Exception, "Vitrine: falha no pre-aquecimento inicial; refaz no proximo ciclo do feed");
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    // Chamado DENTRO da trava do book (Mudou): so agenda, coalescido; o calculo roda fora dela.
    private void Agendar()
    {
        if (Interlocked.Exchange(ref _pendente, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try
            {
                Interlocked.Exchange(ref _pendente, 0);
                AquecerCatalogoEPrecos();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _pendente, 0);
                _log.LogWarning(ex, "Vitrine: falha ao refazer o cache; tenta no proximo ciclo");
            }
        });
    }

    private void AquecerCatalogoEPrecos()
    {
        _catalogo.Aquecer();
        _precos.Aquecer();
    }
}
