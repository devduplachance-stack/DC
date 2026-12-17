using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.Escudos;

/// <summary>
/// O que ja se sabe dos escudos, em memoria (singleton): os POSITIVOS com os bytes (servidos sem tocar o banco) e os
/// negativos com validade. Serve dois fins:
/// 1) zero 404 no navegador: a API so publica "/api/escudos/..." (no /precos e no catalogo) para chave com escudo
///    CONHECIDO; desconhecido sai null e o front fica no brasao de iniciais, sem requisicao de imagem;
/// 2) sem tempestade no banco: centenas de &lt;img&gt; nao viram centenas de consultas ao Postgres.
/// Quem descobre os desconhecidos e o PreAquecimentoEscudos, em segundo plano.
/// </summary>
public sealed class EscudosConhecidos
{
    private readonly ConcurrentDictionary<string, EscudoServido> _positivos = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _negativosAte = new(StringComparer.Ordinal);

    public int Positivos => _positivos.Count;

    /// <summary>Um escudo novo passou a ser conhecido (o /precos precisa ser refeito para publica-lo).</summary>
    public event Action? Novo;

    public EscudoServido? Servido(string chave) => _positivos.GetValueOrDefault(chave);

    /// <summary>Ja decidido (positivo, ou negativo ainda valido): o pre-aquecimento nao consulta de novo.</summary>
    public bool Decidido(string chave, DateTimeOffset agora)
        => _positivos.ContainsKey(chave) || (_negativosAte.TryGetValue(chave, out var ate) && agora < ate);

    public void Positivo(string chave, EscudoServido escudo)
    {
        var novo = !_positivos.ContainsKey(chave);
        _positivos[chave] = escudo;
        _negativosAte.TryRemove(chave, out _);
        if (novo) Novo?.Invoke();
    }

    public void Negativo(string chave, DateTimeOffset ate)
    {
        if (!_positivos.ContainsKey(chave)) _negativosAte[chave] = ate;
    }

    /// <summary>
    /// A URL que pode ir para o front: as da propria API ("/api/escudos/{slug}", "/api/escudos/liga/{slug}") so com
    /// escudo conhecido; senao null (o front desenha o brasao, sem pedir imagem). URL externa (o feed mandou de fato)
    /// passa como veio.
    /// </summary>
    public string? Publicavel(string? url)
        => ChaveDaUrl(url) is { } chave ? (_positivos.ContainsKey(chave) ? url : null) : url;

    /// <summary>Chave do cache de uma URL da propria API; null se a URL nao for de escudo da API.</summary>
    public static string? ChaveDaUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (url.StartsWith(SlugEscudo.PrefixoUrlLiga, StringComparison.Ordinal))
            return SlugEscudo.ChaveLiga(url[SlugEscudo.PrefixoUrlLiga.Length..]);
        if (url.StartsWith(SlugEscudo.PrefixoUrl, StringComparison.Ordinal))
            return url[SlugEscudo.PrefixoUrl.Length..];
        return null;
    }
}

/// <summary>
/// Pre-aquecimento dos escudos, em segundo plano: na subida carrega do banco o que ja se sabe (positivos e negativos)
/// e, a cada Escudos:IntervaloPreAquecimentoSegundos, resolve os escudos dos times e ligas do book que ainda nao estao
/// decididos, UM por vez (com Escudos:EsperaEntreOrigemMs entre eles, para nao martelar a origem). O que resolve
/// passa a ser publicado no /precos no proximo request. A fila comeca pelas LIGAS PRINCIPAIS (ordem da whitelist
/// Vitrine:LigasPrincipais): a 1a passada sai logo apos carregar o banco e aquece primeiro os times das ligas que a
/// home mostra; LigasPrincipaisQuentes completa quando essa parte acaba (log + testes).
/// </summary>
public sealed class PreAquecimentoEscudos : BackgroundService
{
    private readonly IServiceScopeFactory _escopos;
    private readonly PriceBook _book;
    private readonly EscudosConhecidos _conhecidos;
    private readonly TimeProvider _relogio;
    private readonly EscudosOpcoes _opcoes;
    private readonly ILogger<PreAquecimentoEscudos> _log;
    private readonly Vitrine.VitrineOpcoes _vitrine;
    private readonly TaskCompletionSource _principaisQuentes = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PreAquecimentoEscudos(IServiceScopeFactory escopos, PriceBook book, EscudosConhecidos conhecidos, TimeProvider relogio,
        IOptions<EscudosOpcoes> opcoes, ILogger<PreAquecimentoEscudos> log, IOptions<Vitrine.VitrineOpcoes>? vitrine = null)
    {
        _vitrine = vitrine?.Value ?? new Vitrine.VitrineOpcoes();
        _escopos = escopos;
        _book = book;
        _conhecidos = conhecidos;
        _relogio = relogio;
        _opcoes = opcoes.Value;
        _log = log;
    }

    /// <summary>Completa quando os escudos dos times/ligas principais do book estao todos decididos (1a vez).</summary>
    public Task LigasPrincipaisQuentes => _principaisQuentes.Task;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (_opcoes.IntervaloPreAquecimentoSegundos <= 0) return;
        await Task.Yield();
        try
        {
            await CarregarDoBancoAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Escudos: falha ao carregar o cache do banco; segue resolvendo sob demanda");
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await AquecerAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Escudos: falha no pre-aquecimento; tenta no proximo ciclo");
            }
            await Task.Delay(TimeSpan.FromSeconds(_opcoes.IntervaloPreAquecimentoSegundos), _relogio, ct);
        }
    }

    private async Task CarregarDoBancoAsync(CancellationToken ct)
    {
        using var escopo = _escopos.CreateScope();
        var db = escopo.ServiceProvider.GetRequiredService<EscudosDbContext>();
        var validade = TimeSpan.FromHours(_opcoes.TtlNegativoHoras);
        await foreach (var e in db.Escudos.AsNoTracking().AsAsyncEnumerable().WithCancellation(ct))
        {
            if (e.Encontrado && e.Bytes is { Length: > 0 } bytes)
                _conhecidos.Positivo(e.Chave, CacheEscudos.Servir(bytes, e.ContentType ?? "image/png"));
            else if (!e.Encontrado)
                _conhecidos.Negativo(e.Chave, e.AtualizadoEm + validade);
        }
        _log.LogInformation("Escudos: {Positivos} conhecidos carregados do cache", _conhecidos.Positivos);
    }

    /// <summary>Uma passada: os pendentes do book, um por vez, ligas principais primeiro. Publico para os testes.</summary>
    public async Task AquecerAsync(CancellationToken ct)
    {
        var inicio = _relogio.GetTimestamp();
        var pendentes = PendentesComPrioridade();
        var principais = pendentes.Count(p => p.Principal);
        if (principais == 0) MarcarPrincipaisQuentes(inicio, 0);
        var feitos = 0;
        foreach (var (chave, principal) in pendentes)
        {
            ct.ThrowIfCancellationRequested();
            using (var escopo = _escopos.CreateScope())
            {
                var cache = escopo.ServiceProvider.GetRequiredService<CacheEscudos>();
                if (chave.StartsWith(SlugEscudo.PrefixoChaveLiga, StringComparison.Ordinal))
                    await cache.ObterLigaAsync(chave[SlugEscudo.PrefixoChaveLiga.Length..], ct);
                else
                    await cache.ObterAsync(chave, ct);
            }
            if (principal && ++feitos == principais) MarcarPrincipaisQuentes(inicio, principais);
            if (_opcoes.EsperaEntreOrigemMs > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(_opcoes.EsperaEntreOrigemMs), _relogio, ct);
        }
    }

    private void MarcarPrincipaisQuentes(long inicio, int resolvidos)
    {
        if (_principaisQuentes.TrySetResult())
            _log.LogInformation("Escudos: ligas principais aquecidas em {Ms} ms ({Resolvidos} resolvidos agora, {Positivos} conhecidos)",
                (long)_relogio.GetElapsedTime(inicio).TotalMilliseconds, resolvidos, _conhecidos.Positivos);
    }

    /// <summary>Chaves de escudo (times e ligas) que o book publicaria e que ainda nao estao decididas, principais primeiro.</summary>
    public IReadOnlyList<string> Pendentes() => PendentesComPrioridade().Select(p => p.Chave).ToList();

    private List<(string Chave, bool Principal)> PendentesComPrioridade()
    {
        var agora = _relogio.GetUtcNow();
        // Ordem estavel: posicao da liga na whitelist (fora dela = fim), depois o inicio do jogo (o que vem antes aparece antes).
        return _book.Listar()
            .Select(j => (j.Jogo, Posicao: _vitrine.Posicao(Esportes.SportKey(j.Jogo))))
            .OrderBy(x => x.Posicao ?? int.MaxValue).ThenBy(x => x.Jogo.Inicio)
            .SelectMany(x => new[] { x.Jogo.MandanteLogoUrl, x.Jogo.VisitanteLogoUrl, x.Jogo.LigaLogoUrl }
                .Select(EscudosConhecidos.ChaveDaUrl).OfType<string>().Select(c => (Chave: c, Principal: x.Posicao is not null)))
            .DistinctBy(x => x.Chave, StringComparer.Ordinal)
            .Where(x => !_conhecidos.Decidido(x.Chave, agora))
            .ToList();
    }
}
