using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.Escudos;

public sealed class EscudosOpcoes
{
    public const string Secao = "Escudos";

    /// <summary>Por quanto tempo um "a origem nao tem" vale antes de tentar de novo.</summary>
    public int TtlNegativoHoras { get; set; } = 24;

    /// <summary>Cache-Control: max-age do 200 (o navegador guarda o escudo). Padrao: 7 dias.</summary>
    public int MaxAgeSegundos { get; set; } = 7 * 24 * 3600;
}

/// <summary>Escudo pronto para a resposta HTTP. ETag: hash dos bytes (muda se o escudo mudar).</summary>
public sealed record EscudoServido(byte[] Bytes, string ContentType, string ETag);

/// <summary>Uma trava por chave (singleton): o mesmo time nao e baixado em paralelo.</summary>
public sealed class TravasEscudo
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _travas = new();
    public SemaphoreSlim Para(string chave) => _travas.GetOrAdd(chave, _ => new SemaphoreSlim(1, 1));
}

/// <summary>
/// Quem pode virar escudo: os times do price book (o nome original, com acento, e a liga para
/// desempatar na origem) e os times com override na origem. Jogadores de tenis nunca. Chave fora disso responde 404 sem tocar
/// cache nem origem: ninguem enche o banco nem martela a origem com slugs inventados.
/// </summary>
public interface ICatalogoTimes
{
    (string Nome, string? Liga)? Buscar(string chave);
}

/// <summary>
/// Quem pode virar badge de liga: so as ligas do mapa (slug -> nome + id na origem). Slug fora disso
/// responde 404 sem tocar cache nem origem, como os times.
/// </summary>
public interface ICatalogoLigas
{
    LigaParaEscudo? Buscar(string slug);
}

/// <summary>O que a origem precisa para achar o badge: nome, id na origem e, se houver, a URL fixa.</summary>
public sealed record LigaParaEscudo(string Nome, string? IdTheSportsDb, string? BadgeUrlOverride = null);

public sealed class CatalogoTimesDoBook : ICatalogoTimes
{
    private readonly PriceBook _book;
    private readonly IReadOnlyCollection<string> _extras;

    public CatalogoTimesDoBook(PriceBook book, IEnumerable<string> chavesExtras)
    {
        _book = book;
        _extras = chavesExtras.ToHashSet();
    }

    public (string Nome, string? Liga)? Buscar(string chave)
    {
        foreach (var j in _book.Listar())
        {
            // Tenis: jogadores, nao times. Nunca vira escudo (nem toca cache/origem): 404.
            if (Esportes.SemEscudo(Esportes.DoJogo(j.Jogo)))
                continue;
            if (SlugEscudo.Slug(j.Jogo.Mandante) == chave) return (j.Jogo.Mandante, j.Jogo.Liga);
            if (SlugEscudo.Slug(j.Jogo.Visitante) == chave) return (j.Jogo.Visitante, j.Jogo.Liga);
        }
        // Override sem jogo no book: a origem resolve pelo id; o nome e so para o log.
        return _extras.Contains(chave) ? (chave, null) : null;
    }
}

/// <summary>
/// Cache sob demanda dos escudos (Postgres em producao, InMemory em dev):
/// hit positivo -> serve; hit negativo dentro do TTL -> null (404) sem chamar a origem;
/// miss ou negativo vencido -> origem -> upsert (positivo ou negativo) -> serve.
/// Falha passageira da origem: nao grava nada (null agora, tenta de novo na proxima).
/// Positivo nao expira: o escudo de um time quase nunca muda (apagar a linha forca rebaixar).
/// </summary>
public sealed class CacheEscudos
{
    private readonly EscudosDbContext _db;
    private readonly IFonteEscudo _fonte;
    private readonly ICatalogoTimes _catalogo;
    private readonly IFonteEscudoLiga _fonteLiga;
    private readonly ICatalogoLigas _catalogoLigas;
    private readonly TravasEscudo _travas;
    private readonly TimeProvider _relogio;
    private readonly EscudosOpcoes _opcoes;
    private readonly ILogger<CacheEscudos> _log;

    public CacheEscudos(
        EscudosDbContext db, IFonteEscudo fonte, ICatalogoTimes catalogo,
        IFonteEscudoLiga fonteLiga, ICatalogoLigas catalogoLigas, TravasEscudo travas,
        TimeProvider relogio, IOptions<EscudosOpcoes> opcoes, ILogger<CacheEscudos> log)
    {
        _db = db;
        _fonte = fonte;
        _catalogo = catalogo;
        _fonteLiga = fonteLiga;
        _catalogoLigas = catalogoLigas;
        _travas = travas;
        _relogio = relogio;
        _opcoes = opcoes.Value;
        _log = log;
    }

    /// <summary>Escudo do time, ou null (404: sem escudo, chave desconhecida ou origem fora agora).</summary>
    public async Task<EscudoServido?> ObterAsync(string chave, CancellationToken ct)
    {
        if (!SlugEscudo.Valida(chave)) return null;

        // Caminho rapido, sem trava: o caso comum depois do primeiro acesso.
        var linha = await LerAsync(chave, ct);
        if (Decidido(linha, out var servido)) return servido;

        if (_catalogo.Buscar(chave) is not { } time) return null;
        return await ResolverEGravarAsync(chave, c => _fonte.ResolverAsync(time.Nome, time.Liga, c), ct);
    }

    /// <summary>
    /// Badge da liga, ou null (404). Mesma esteira dos times, com a chave do cache em namespace proprio
    /// ("liga:{slug}") e o gate no catalogo de ligas (so as do mapa).
    /// </summary>
    public async Task<EscudoServido?> ObterLigaAsync(string slug, CancellationToken ct)
    {
        if (!SlugEscudo.Valida(slug)) return null;
        // Gate antes do banco: slug fora do mapa nem le o cache.
        if (_catalogoLigas.Buscar(slug) is not { } liga) return null;

        var chave = SlugEscudo.ChaveLiga(slug);
        var linha = await LerAsync(chave, ct);
        if (Decidido(linha, out var servido)) return servido;

        return await ResolverEGravarAsync(chave, c => _fonteLiga.ResolverLigaAsync(liga, c), ct);
    }

    /// <summary>Miss: trava por chave, confere de novo, chama a origem e grava (positivo ou negativo).</summary>
    private async Task<EscudoServido?> ResolverEGravarAsync(
        string chave, Func<CancellationToken, Task<EscudoResolvido?>> origem, CancellationToken ct)
    {
        var trava = _travas.Para(chave);
        await trava.WaitAsync(ct);
        try
        {
            // Quem esperou a trava pode encontrar o trabalho feito.
            var linha = await LerAsync(chave, ct);
            if (Decidido(linha, out var servido)) return servido;

            EscudoResolvido? resolvido;
            try
            {
                resolvido = await origem(ct);
            }
            catch (EscudoOrigemIndisponivelException ex)
            {
                _log.LogWarning("Escudo {Chave}: origem indisponivel ({Motivo}); nada gravado, tenta na proxima", chave, ex.Message);
                return null;
            }

            await GravarAsync(chave, resolvido, ct);
            return resolvido is null ? null : Servir(resolvido.Bytes, resolvido.ContentType);
        }
        finally
        {
            trava.Release();
        }
    }

    private Task<EscudoArmazenado?> LerAsync(string chave, CancellationToken ct)
        => _db.Escudos.AsNoTracking().FirstOrDefaultAsync(e => e.Chave == chave, ct);

    /// <summary>True se a linha ja decide a resposta: positivo (serve) ou negativo dentro do TTL (404).</summary>
    private bool Decidido(EscudoArmazenado? linha, out EscudoServido? servido)
    {
        servido = null;
        if (linha is null) return false;
        if (linha.Encontrado && linha.Bytes is { Length: > 0 } bytes)
        {
            servido = Servir(bytes, linha.ContentType ?? "image/png");
            return true;
        }
        return !linha.Encontrado && _relogio.GetUtcNow() < linha.AtualizadoEm.AddHours(_opcoes.TtlNegativoHoras);
    }

    private async Task GravarAsync(string chave, EscudoResolvido? resolvido, CancellationToken ct)
    {
        var linha = await _db.Escudos.FirstOrDefaultAsync(e => e.Chave == chave, ct);
        if (linha is null)
        {
            linha = new EscudoArmazenado { Chave = chave };
            _db.Escudos.Add(linha);
        }
        linha.Encontrado = resolvido is not null;
        linha.Bytes = resolvido?.Bytes;
        linha.ContentType = resolvido?.ContentType;
        linha.AtualizadoEm = _relogio.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            // Outra instancia gravou a mesma chave antes: o escudo ja esta no cache; segue servindo.
            _log.LogInformation(ex, "Escudo {Chave}: gravado por outra instancia", chave);
            _db.ChangeTracker.Clear();
        }
    }

    private static EscudoServido Servir(byte[] bytes, string contentType)
        => new(bytes, contentType, $"\"{Convert.ToHexString(SHA256.HashData(bytes), 0, 16).ToLowerInvariant()}\"");
}
