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
/// passa a ser publicado no /precos no proximo request.
/// </summary>
public sealed class PreAquecimentoEscudos : BackgroundService
{
    private readonly IServiceScopeFactory _escopos;
    private readonly PriceBook _book;
    private readonly EscudosConhecidos _conhecidos;
    private readonly TimeProvider _relogio;
    private readonly EscudosOpcoes _opcoes;
    private readonly ILogger<PreAquecimentoEscudos> _log;

    public PreAquecimentoEscudos(IServiceScopeFactory escopos, PriceBook book, EscudosConhecidos conhecidos, TimeProvider relogio,
        IOptions<EscudosOpcoes> opcoes, ILogger<PreAquecimentoEscudos> log)
    {
        _escopos = escopos;
        _book = book;
        _conhecidos = conhecidos;
        _relogio = relogio;
        _opcoes = opcoes.Value;
        _log = log;
    }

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

    /// <summary>Uma passada: os pendentes do book, um por vez. Publico para os testes.</summary>
    public async Task AquecerAsync(CancellationToken ct)
    {
        foreach (var chave in Pendentes())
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
            if (_opcoes.EsperaEntreOrigemMs > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(_opcoes.EsperaEntreOrigemMs), _relogio, ct);
        }
    }

    /// <summary>Chaves de escudo (times e ligas) que o book publicaria e que ainda nao estao decididas.</summary>
    public IReadOnlyList<string> Pendentes()
    {
        var agora = _relogio.GetUtcNow();
        return _book.Listar()
            .SelectMany(j => new[] { j.Jogo.MandanteLogoUrl, j.Jogo.VisitanteLogoUrl, j.Jogo.LigaLogoUrl })
            .Select(EscudosConhecidos.ChaveDaUrl)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Where(c => !_conhecidos.Decidido(c, agora))
            .ToList();
    }
}
