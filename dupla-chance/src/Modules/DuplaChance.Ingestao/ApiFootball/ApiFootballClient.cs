using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.ApiFootball;

/// <summary>
/// Cota da API-Football lida dos headers da ultima resposta (ou de /status). Null = nao informado.
/// </summary>
/// <param name="RestanteDia">x-ratelimit-requests-remaining (cota diaria).</param>
/// <param name="LimiteDia">x-ratelimit-requests-limit.</param>
/// <param name="RestanteMinuto">X-RateLimit-Remaining (por minuto).</param>
/// <param name="LimiteMinuto">X-RateLimit-Limit.</param>
/// <param name="Em">Quando foi lida.</param>
public sealed record CotaApiFootball(int? RestanteDia, int? LimiteDia, int? RestanteMinuto, int? LimiteMinuto, DateTimeOffset Em);

/// <summary>A API respondeu, mas com erro (HTTP != 2xx ou "errors" preenchido: chave invalida, cota, parametro).</summary>
public sealed class ApiFootballException : Exception
{
    public ApiFootballException(string mensagem, Exception? interna = null) : base(mensagem, interna) { }
}

/// <summary>
/// Cliente HTTP puro da API-Football v3: so GET, devolve DTOs. Nao conhece o dominio da casa nem o
/// banco. Guarda a cota da ultima resposta (headers de rate limit) para quem chama decidir se busca.
/// Singleton: o HttpClient vem do IHttpClientFactory a cada chamada.
/// </summary>
public sealed class ApiFootballClient
{
    public const string NomeHttpClient = "api-football";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _fabrica;
    private readonly ApiFootballOpcoes _opcoes;
    private readonly TimeProvider _relogio;
    private CotaApiFootball? _cota;

    public ApiFootballClient(IHttpClientFactory fabrica, IOptions<ApiFootballOpcoes> opcoes, TimeProvider relogio)
    {
        _fabrica = fabrica;
        _opcoes = opcoes.Value;
        _relogio = relogio;
    }

    public bool TemChave => !string.IsNullOrWhiteSpace(_opcoes.ApiKey);

    /// <summary>Cota vista na ultima resposta; null antes da primeira chamada.</summary>
    public CotaApiFootball? CotaAtual => Volatile.Read(ref _cota);

    /// <summary>
    /// GET /status: plano e requisicoes do dia. Nao conta na cota. Atualiza CotaAtual pelo corpo
    /// (requests.limit_day - requests.current), que vale mesmo sem os headers.
    /// </summary>
    public async Task<CotaApiFootball> ObterStatusAsync(CancellationToken ct = default)
    {
        var (corpo, _) = await GetAsync<JsonElement>("status", ct);
        // /status manda "response" como objeto (os outros endpoints, como lista).
        var status = corpo.ValueKind == JsonValueKind.Object ? corpo.Deserialize<AfStatusConta>(Json) : null;
        var atual = CotaAtual;
        var cota = new CotaApiFootball(
            status?.Requests is { } r ? Math.Max(0, r.LimitDay - r.Current) : atual?.RestanteDia,
            status?.Requests?.LimitDay ?? atual?.LimiteDia,
            atual?.RestanteMinuto,
            atual?.LimiteMinuto,
            _relogio.GetUtcNow());
        Volatile.Write(ref _cota, cota);
        return cota;
    }

    /// <summary>GET /fixtures?league&amp;season&amp;next&amp;timezone: os proximos N jogos da liga.</summary>
    public async Task<IReadOnlyList<AfFixtureItem>> ProximosJogosAsync(int ligaId, int season, int proximos, CancellationToken ct = default)
    {
        var (r, _) = await GetAsync<List<AfFixtureItem>>(
            $"fixtures?league={ligaId}&season={season}&next={proximos}&timezone={Uri.EscapeDataString(_opcoes.Fuso)}", ct);
        return r ?? [];
    }

    /// <summary>
    /// GET /fixtures?ids=a-b-c (ate 20 por chamada): estado e placar de jogos conhecidos, para fechar
    /// mercados de jogo que comecou/acabou e para a liquidacao (goals do jogo finalizado).
    /// </summary>
    public async Task<IReadOnlyList<AfFixtureItem>> JogosPorIdAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return [];
        if (ids.Count > 20) throw new ArgumentException("A API aceita no maximo 20 ids por chamada.", nameof(ids));
        var (r, _) = await GetAsync<List<AfFixtureItem>>(
            $"fixtures?ids={string.Join('-', ids)}&timezone={Uri.EscapeDataString(_opcoes.Fuso)}", ct);
        return r ?? [];
    }

    /// <summary>GET /odds?league&amp;season&amp;bookmaker&amp;page: uma pagina (10 jogos) das odds pre-jogo.</summary>
    public async Task<(IReadOnlyList<AfOddsItem> Itens, AfPaging? Paginacao)> OddsAsync(
        int ligaId, int season, int bookmakerId, int pagina, CancellationToken ct = default)
    {
        var (r, paging) = await GetAsync<List<AfOddsItem>>(
            $"odds?league={ligaId}&season={season}&bookmaker={bookmakerId}&page={pagina}", ct);
        return (r ?? [], paging);
    }

    /// <summary>GET /odds/bets: ids e nomes dos tipos de aposta pre-jogo (quem chama deve cachear).</summary>
    public async Task<IReadOnlyList<AfIdNome>> TiposDeApostaAsync(CancellationToken ct = default)
        => (await GetAsync<List<AfIdNome>>("odds/bets", ct)).Corpo ?? [];

    /// <summary>GET /odds/bookmakers: casas disponiveis (quem chama deve cachear).</summary>
    public async Task<IReadOnlyList<AfIdNome>> CasasAsync(CancellationToken ct = default)
        => (await GetAsync<List<AfIdNome>>("odds/bookmakers", ct)).Corpo ?? [];

    /// <summary>
    /// GET /odds/live (preparado, NAO usado): ao vivo os ids de aposta sao outros (ver /odds/live/bets)
    /// e o formato difere do pre-jogo. Devolve o JSON cru ate existir o mapeamento ao vivo.
    /// </summary>
    public async Task<JsonElement> OddsAoVivoAsync(int ligaId, CancellationToken ct = default)
        => (await GetAsync<JsonElement>($"odds/live?league={ligaId}", ct)).Corpo;

    private async Task<(T? Corpo, AfPaging? Paginacao)> GetAsync<T>(string caminho, CancellationToken ct)
    {
        if (!TemChave)
            throw new ApiFootballException("ApiFootball:ApiKey nao configurada.");

        using var http = _fabrica.CreateClient(NomeHttpClient);
        using var pedido = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri(), caminho));
        pedido.Headers.Add("x-apisports-key", _opcoes.ApiKey);

        using var resposta = await http.SendAsync(pedido, HttpCompletionOption.ResponseHeadersRead, ct);
        LerCota(resposta.Headers);

        if (!resposta.IsSuccessStatusCode)
            throw new ApiFootballException($"API-Football GET /{RotaSemQuery(caminho)}: HTTP {(int)resposta.StatusCode}.");

        AfEnvelope<T>? envelope;
        try
        {
            await using var corpo = await resposta.Content.ReadAsStreamAsync(ct);
            envelope = await JsonSerializer.DeserializeAsync<AfEnvelope<T>>(corpo, Json, ct);
        }
        catch (JsonException ex)
        {
            throw new ApiFootballException($"API-Football GET /{RotaSemQuery(caminho)}: JSON inesperado.", ex);
        }

        if (envelope is null)
            throw new ApiFootballException($"API-Football GET /{RotaSemQuery(caminho)}: resposta vazia.");

        var erro = DescreverErros(envelope.Errors);
        if (erro is not null)
            throw new ApiFootballException($"API-Football GET /{RotaSemQuery(caminho)}: {erro}");

        return (envelope.Response, envelope.Paging);
    }

    private Uri BaseUri() => new(_opcoes.BaseUrl.TrimEnd('/') + "/");

    // Nunca loga a query inteira junto com a chave; a chave vai no header, mas a rota basta para o log.
    private static string RotaSemQuery(string caminho) => caminho.Split('?')[0];

    /// <summary>"errors": [] (ok) ou { "campo": "mensagem" } / ["mensagem"] (erro).</summary>
    internal static string? DescreverErros(JsonElement erros) => erros.ValueKind switch
    {
        JsonValueKind.Object when erros.EnumerateObject().Any()
            => string.Join("; ", erros.EnumerateObject().Select(p => $"{p.Name}: {p.Value}")),
        JsonValueKind.Array when erros.GetArrayLength() > 0
            => string.Join("; ", erros.EnumerateArray().Select(e => e.ToString())),
        _ => null,
    };

    private void LerCota(HttpResponseHeaders h)
    {
        var atual = CotaAtual;
        var cota = new CotaApiFootball(
            Inteiro(h, "x-ratelimit-requests-remaining") ?? atual?.RestanteDia,
            Inteiro(h, "x-ratelimit-requests-limit") ?? atual?.LimiteDia,
            Inteiro(h, "X-RateLimit-Remaining"),
            Inteiro(h, "X-RateLimit-Limit"),
            _relogio.GetUtcNow());
        Volatile.Write(ref _cota, cota);
    }

    private static int? Inteiro(HttpResponseHeaders h, string nome)
        => h.TryGetValues(nome, out var v)
           && int.TryParse(v.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n
            : null;
}
