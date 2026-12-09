using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.Escudos;

/// <summary>Configuracao "TheSportsDb:*" (nao secreta com a chave publica de teste).</summary>
public sealed class TheSportsDbOpcoes
{
    public const string Secao = "TheSportsDb";

    /// <summary>
    /// Chave da API v1. "123" e a chave publica de teste (a antiga "3" foi desativada pelo TheSportsDB:
    /// responde 403). Chave paga: por env (TheSportsDb__ApiKey), nunca em arquivo versionado.
    /// </summary>
    public string ApiKey { get; set; } = "123";

    public string BaseApi { get; set; } = "https://www.thesportsdb.com/api/v1/json";

    /// <summary>
    /// Override nome do time -> idTeam do TheSportsDB, para times que a busca por nome erra ou nao
    /// acha (ex.: "Atlético-MG"). A chave pode vir com ou sem acento: compara pelo slug.
    /// </summary>
    public Dictionary<string, string> IdsPorTime { get; set; } = new();

    public int TimeoutSegundos { get; set; } = 10;

    /// <summary>
    /// Hosts de onde a imagem pode ser baixada. A URL vem dos dados do TheSportsDB (editados pela
    /// comunidade): sem esta lista, um strBadge malicioso faria a API buscar enderecos internos (SSRF).
    /// upload.wikimedia.org: badges fixos de liga (LigaTheOddsApi.BadgeUrlOverride).
    /// </summary>
    public string[] HostsImagem { get; set; } = ["r2.thesportsdb.com", "www.thesportsdb.com", "upload.wikimedia.org"];

    /// <summary>Teto do download do escudo; maior que isso e descartado (null).</summary>
    public int TamanhoMaximoBytes { get; set; } = 1_000_000;
}

/// <summary>
/// Origem padrao dos escudos: TheSportsDB v1. Acha o time (searchteams.php?t=nome, ou
/// lookupteam.php?id= pelo override) ou a liga (lookupleague.php?id=, ou pelo nome em all_leagues.php),
/// pega strBadge (ou strLogo) e baixa os bytes. Nao guarda nada:
/// o cache e do CacheEscudos. Singleton; HttpClient do IHttpClientFactory a cada chamada.
/// Log sem query nem caminho com a chave (a chave vai no path da URL da v1).
/// </summary>
public sealed class TheSportsDbFonteEscudo : IFonteEscudo, IFonteEscudoLiga
{
    public const string NomeHttpClient = "escudos";

    /// <summary>
    /// User-Agent generico do HttpClient de escudos: o Wikimedia responde 403 a pedido sem UA (o .NET
    /// nao manda nenhum por padrao). Sem dado do usuario nem do ambiente.
    /// </summary>
    public const string UserAgent = "DuplaChance-Escudos/1.0";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _fabrica;
    private readonly TheSportsDbOpcoes _opcoes;
    private readonly ILogger<TheSportsDbFonteEscudo> _log;
    private readonly Dictionary<string, string> _overrides;

    public TheSportsDbFonteEscudo(IHttpClientFactory fabrica, IOptions<TheSportsDbOpcoes> opcoes, ILogger<TheSportsDbFonteEscudo> log)
    {
        _fabrica = fabrica;
        _opcoes = opcoes.Value;
        _log = log;
        _overrides = _opcoes.IdsPorTime
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .GroupBy(kv => SlugEscudo.Slug(kv.Key))
            .ToDictionary(g => g.Key, g => g.Last().Value.Trim());
    }

    /// <summary>Slugs dos times com override: o cache aceita essas chaves mesmo fora do price book.</summary>
    public IReadOnlyDictionary<string, string> Overrides => _overrides;

    public async Task<EscudoResolvido?> ResolverAsync(string nomeTime, string? liga, CancellationToken ct)
    {
        var slug = SlugEscudo.Slug(nomeTime);
        TimeTsdb? time;
        if (_overrides.TryGetValue(slug, out var id))
        {
            var r = await GetJsonAsync<RespostaTimes>($"lookupteam.php?id={Uri.EscapeDataString(id)}", ct);
            time = r?.Teams?.FirstOrDefault(t => t.IdTeam == id);
        }
        else
        {
            var r = await GetJsonAsync<RespostaTimes>($"searchteams.php?t={Uri.EscapeDataString(nomeTime.Trim())}", ct);
            time = Escolher(r?.Teams, nomeTime, liga);
        }

        var url = Limpo(time?.StrBadge) ?? Limpo(time?.StrLogo);
        if (url is null)
        {
            _log.LogInformation("Escudo: TheSportsDB nao tem escudo para {Chave}", slug);
            return null;
        }
        return await BaixarAsync(url, slug, ct);
    }

    public async Task<EscudoResolvido?> ResolverLigaAsync(LigaParaEscudo liga, CancellationToken ct)
    {
        var nomeLiga = liga.Nome;
        var chave = SlugEscudo.ChaveLiga(SlugEscudo.Slug(nomeLiga));

        // URL fixa: direto ao download (mesma allowlist, teto e tipo), sem lookup.
        if (Limpo(liga.BadgeUrlOverride) is { } fixa)
            return await BaixarAsync(fixa, chave, ct);

        var id = Limpo(liga.IdTheSportsDb);
        if (id is null)
        {
            // Sem id fixo: acha o idLeague pelo nome (a lista nao traz o badge; o lookup traz).
            var todas = await GetJsonAsync<RespostaLigas>("all_leagues.php", ct);
            id = EscolherLiga(todas?.Leagues, nomeLiga)?.IdLeague;
            if (id is null)
            {
                _log.LogInformation("Escudo: TheSportsDB nao achou a liga {Chave} pelo nome", chave);
                return null;
            }
        }

        var r = await GetJsonAsync<RespostaLigas>($"lookupleague.php?id={Uri.EscapeDataString(id)}", ct);
        var achada = r?.Leagues?.FirstOrDefault(l => l.IdLeague == id);
        var url = Limpo(achada?.StrBadge) ?? Limpo(achada?.StrLogo);
        if (url is null)
        {
            _log.LogInformation("Escudo: TheSportsDB nao tem badge para {Chave}", chave);
            return null;
        }
        return await BaixarAsync(url, chave, ct);
    }

    /// <summary>Liga de futebol cujo nome (ou um dos nomes alternativos) bate com o nosso pelo slug.</summary>
    public static LigaTsdb? EscolherLiga(IReadOnlyList<LigaTsdb>? ligas, string nomeLiga)
    {
        var slug = SlugEscudo.Slug(nomeLiga);
        return (ligas ?? [])
            .Where(l => string.Equals(l.StrSport, "Soccer", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault(l => SlugEscudo.Slug(l.StrLeague ?? "") == slug
                                 || (l.StrLeagueAlternate ?? "").Split(',').Any(a => SlugEscudo.Slug(a) == slug));
    }

    /// <summary>
    /// Entre os resultados da busca: so futebol; prefere nome identico (pelo slug) e, empatando, a liga
    /// que compartilha uma palavra com a nossa ("Brasileirão Série A" ~ "Brazilian Serie A"); senao o
    /// primeiro de futebol. Null = nenhum de futebol.
    /// </summary>
    public static TimeTsdb? Escolher(IReadOnlyList<TimeTsdb>? times, string nomeTime, string? liga)
    {
        var futebol = (times ?? []).Where(t => string.Equals(t.StrSport, "Soccer", StringComparison.OrdinalIgnoreCase)).ToList();
        if (futebol.Count == 0) return null;

        var slug = SlugEscudo.Slug(nomeTime);
        var palavrasLiga = Palavras(liga);
        return futebol
            .OrderByDescending(t => SlugEscudo.Slug(t.StrTeam ?? "") == slug)
            .ThenByDescending(t => Palavras(t.StrLeague).Overlaps(palavrasLiga))
            .First();

        static HashSet<string> Palavras(string? s)
            => SlugEscudo.Slug(s ?? "").Split('-').Where(p => p.Length >= 4).ToHashSet();
    }

    private async Task<T?> GetJsonAsync<T>(string recurso, CancellationToken ct)
    {
        var url = $"{_opcoes.BaseApi.TrimEnd('/')}/{Uri.EscapeDataString(_opcoes.ApiKey)}/{recurso}";
        try
        {
            using var http = _fabrica.CreateClient(NomeHttpClient);
            using var resposta = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resposta.StatusCode == HttpStatusCode.NotFound)
                return default;
            if (!resposta.IsSuccessStatusCode)
                throw new EscudoOrigemIndisponivelException(
                    $"TheSportsDB {RotaSemQuery(recurso)}: HTTP {(int)resposta.StatusCode}.");

            await using var corpo = await resposta.Content.ReadAsStreamAsync(ct);
            return await JsonSerializer.DeserializeAsync<T>(corpo, Json, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw new EscudoOrigemIndisponivelException($"TheSportsDB {RotaSemQuery(recurso)}: {ex.GetType().Name}.", ex);
        }
    }

    /// <summary>Baixa a imagem. HTTP != 2xx, tipo que nao e imagem ou grande demais: null.</summary>
    private async Task<EscudoResolvido?> BaixarAsync(string url, string slug, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !_opcoes.HostsImagem.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
        {
            _log.LogWarning("Escudo {Chave}: URL de imagem fora dos hosts permitidos (TheSportsDb:HostsImagem)", slug);
            return null;
        }

        try
        {
            using var http = _fabrica.CreateClient(NomeHttpClient);
            using var resposta = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resposta.IsSuccessStatusCode)
            {
                _log.LogWarning("Escudo {Chave}: download em {Host}{Rota} respondeu HTTP {Status}",
                    slug, uri.Host, uri.AbsolutePath, (int)resposta.StatusCode);
                return null;
            }

            var tipo = resposta.Content.Headers.ContentType?.MediaType ?? "image/png";
            if (!tipo.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                _log.LogWarning("Escudo {Chave}: a origem devolveu {Tipo}, nao imagem", slug, tipo);
                return null;
            }
            if (resposta.Content.Headers.ContentLength > _opcoes.TamanhoMaximoBytes)
                return null;

            await using var corpo = await resposta.Content.ReadAsStreamAsync(ct);
            using var memoria = new MemoryStream();
            var buffer = new byte[81920];
            int lidos;
            while ((lidos = await corpo.ReadAsync(buffer, ct)) > 0)
            {
                if (memoria.Length + lidos > _opcoes.TamanhoMaximoBytes) return null;
                memoria.Write(buffer, 0, lidos);
            }
            return memoria.Length == 0 ? null : new EscudoResolvido(memoria.ToArray(), tipo);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw new EscudoOrigemIndisponivelException($"download do escudo em {uri.Host}: {ex.GetType().Name}.", ex);
        }
    }

    /// <summary>So o nome do recurso ("searchteams.php"): sem query e sem o caminho com a chave.</summary>
    internal static string RotaSemQuery(string recurso) => recurso.Split('?')[0];

    private static string? Limpo(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    internal sealed record RespostaTimes([property: JsonPropertyName("teams")] IReadOnlyList<TimeTsdb>? Teams);

    internal sealed record RespostaLigas([property: JsonPropertyName("leagues")] IReadOnlyList<LigaTsdb>? Leagues);

    public sealed record LigaTsdb(
        [property: JsonPropertyName("idLeague")] string? IdLeague,
        [property: JsonPropertyName("strLeague")] string? StrLeague,
        [property: JsonPropertyName("strLeagueAlternate")] string? StrLeagueAlternate,
        [property: JsonPropertyName("strSport")] string? StrSport,
        [property: JsonPropertyName("strBadge")] string? StrBadge,
        [property: JsonPropertyName("strLogo")] string? StrLogo);

    public sealed record TimeTsdb(
        [property: JsonPropertyName("idTeam")] string? IdTeam,
        [property: JsonPropertyName("strTeam")] string? StrTeam,
        [property: JsonPropertyName("strSport")] string? StrSport,
        [property: JsonPropertyName("strLeague")] string? StrLeague,
        [property: JsonPropertyName("strBadge")] string? StrBadge,
        [property: JsonPropertyName("strLogo")] string? StrLogo);
}
