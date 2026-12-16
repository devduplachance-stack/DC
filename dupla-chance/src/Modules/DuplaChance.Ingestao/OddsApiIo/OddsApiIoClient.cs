using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>A API respondeu com erro (HTTP != 2xx depois das tentativas, JSON inesperado) ou nao ha chave.</summary>
public sealed class OddsApiIoException : Exception
{
    public OddsApiIoException(string mensagem, HttpStatusCode? status = null, Exception? interna = null) : base(mensagem, interna)
        => Status = status;

    public HttpStatusCode? Status { get; }
}

/// <summary>
/// Resposta de /odds/multi: os eventos, os ids que nao existem mais (header X-Missing-Event-Ids) e, com
/// includeSeq=true, o seq do WebSocket do snapshot (header X-OddsAPI-Seq) para reconectar com lastSeq.
/// </summary>
public sealed record OddsMulti(IReadOnlyList<OiEventoOdds> Eventos, IReadOnlyList<long> Ausentes, long? Seq = null);

/// <summary>
/// Cliente HTTP puro do odds-api.io v3: so GET, devolve DTOs. A chave vai na QUERY (apiKey): nenhuma
/// mensagem/log leva a query (RotaSemQuery) e o HttpClient nomeado e registrado sem os loggers do
/// IHttpClientFactory (que logariam a URL inteira). Respostas sempre gzip (HttpClient com descompressao).
/// 429: espera o Retry-After (ou backoff) e tenta de novo; 5xx/timeout/rede: backoff exponencial (5xx nao
/// conta na cota); 400/401/403/404: erro na hora, sem nova tentativa. Ate MaxTentativas por chamada.
/// Singleton: o HttpClient vem do IHttpClientFactory a cada chamada.
/// </summary>
public sealed class OddsApiIoClient
{
    public const string NomeHttpClient = "odds-api-io";
    public const int MaxEventosMulti = 10;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _fabrica;
    private readonly OddsApiIoOpcoes _opcoes;
    private readonly TimeProvider _relogio;
    private readonly Func<TimeSpan, CancellationToken, Task> _esperar;
    private CotaOddsApiIo? _cota;
    private int _requisicoes;

    public OddsApiIoClient(
        IHttpClientFactory fabrica, IOptions<OddsApiIoOpcoes> opcoes, TimeProvider relogio,
        Func<TimeSpan, CancellationToken, Task>? esperar = null)
    {
        _fabrica = fabrica;
        _opcoes = opcoes.Value;
        _relogio = relogio;
        _esperar = esperar ?? ((t, ct) => Task.Delay(t, relogio, ct));
    }

    public bool TemChave => !string.IsNullOrWhiteSpace(_opcoes.ApiKey);

    /// <summary>Cota vista na ultima resposta; null antes da primeira chamada.</summary>
    public CotaOddsApiIo? CotaAtual => Volatile.Read(ref _cota);

    /// <summary>Requisicoes HTTP feitas por este processo (tentativas incluidas).</summary>
    public int Requisicoes => Volatile.Read(ref _requisicoes);

    /// <summary>GET /bookmakers (sem chave): status ok/degraded/down de cada casa.</summary>
    public async Task<IReadOnlyList<OiCasa>> CasasAsync(CancellationToken ct = default)
        => await GetAsync<List<OiCasa>>("bookmakers", null, comChave: false, ct) ?? [];

    /// <summary>GET /leagues?sport=: ligas do esporte ({name, slug, eventsCount}).</summary>
    public async Task<IReadOnlyList<OiLiga>> LigasAsync(string sport, CancellationToken ct = default)
        => await GetAsync<List<OiLiga>>("leagues", $"sport={Uri.EscapeDataString(sport)}", comChave: true, ct) ?? [];

    /// <summary>
    /// GET /events?sport&amp;status=pending&amp;from&amp;to&amp;limit&amp;skip, paginado: pagina cheia (= limit) pede a
    /// proxima, ate MaxPaginasEventos.
    /// </summary>
    public async Task<IReadOnlyList<OiEvento>> EventosAsync(
        string sport, DateTimeOffset? de, DateTimeOffset? ate, CancellationToken ct = default, string status = "pending")
    {
        var limite = Math.Clamp(_opcoes.EventosPorPagina, 1, 5000);
        var todos = new List<OiEvento>();
        for (var pagina = 0; pagina < Math.Max(1, _opcoes.MaxPaginasEventos); pagina++)
        {
            var query = $"sport={Uri.EscapeDataString(sport)}&status={Uri.EscapeDataString(status)}" +
                        (de is { } d ? $"&from={Rfc3339(d)}" : "") + (ate is { } a ? $"&to={Rfc3339(a)}" : "") +
                        $"&limit={limite.ToString(CultureInfo.InvariantCulture)}&skip={(pagina * limite).ToString(CultureInfo.InvariantCulture)}";
            var lote = await GetAsync<List<OiEvento>>("events", query, comChave: true, ct) ?? [];
            todos.AddRange(lote);
            if (lote.Count < limite) break;
        }
        return todos.DistinctBy(e => e.Id).ToList();
    }

    /// <summary>
    /// GET /odds/multi?eventIds (max 10, conta como 1 requisicao)&amp;bookmakers&amp;markets. Ids que nao existem
    /// mais vem no header X-Missing-Event-Ids (400 so se nenhum existir).
    /// </summary>
    public async Task<OddsMulti> OddsMultiAsync(
        IReadOnlyList<long> eventIds, IReadOnlyList<string> casas, string mercados, CancellationToken ct = default, bool includeSeq = false)
    {
        if (eventIds.Count is 0 or > MaxEventosMulti)
            throw new ArgumentOutOfRangeException(nameof(eventIds), $"/odds/multi aceita de 1 a {MaxEventosMulti} eventos.");
        var ausentes = new List<long>();
        long? seq = null;
        var query = $"eventIds={string.Join(',', eventIds.Select(i => i.ToString(CultureInfo.InvariantCulture)))}" +
                    $"&bookmakers={Uri.EscapeDataString(string.Join(',', casas))}" +
                    (string.IsNullOrWhiteSpace(mercados) ? "" : $"&markets={Uri.EscapeDataString(mercados)}") +
                    // Volume casado do Betfair (orderBook.marketMatched): sem ele o gate de liquidez trata o exchange como
                    // iliquido e o pre-jogo nunca tem ancora sharp. (O WS ao vivo ja pede o mesmo.)
                    "&includeOrderBook=true" +
                    (includeSeq ? "&includeSeq=true" : "");
        var eventos = await GetAsync<List<OiEventoOdds>>("odds/multi", query, comChave: true, ct, h =>
        {
            if (h.TryGetValues("X-OddsAPI-Seq", out var sv) && long.TryParse(sv.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                seq = n;
            if (h.TryGetValues("X-Missing-Event-Ids", out var v))
                foreach (var parte in string.Join(',', v).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (long.TryParse(parte, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                        ausentes.Add(id);
        }) ?? [];
        return new OddsMulti(eventos, ausentes, seq);
    }

    /// <summary>GET /events/{id}: metadados, status e placar de um evento (null = 404, evento removido).</summary>
    public async Task<OiEvento?> EventoAsync(long id, CancellationToken ct = default)
    {
        try
        {
            return await GetAsync<OiEvento>($"events/{id.ToString(CultureInfo.InvariantCulture)}", null, comChave: true, ct);
        }
        catch (OddsApiIoException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// POST /settlements/grade: ate 50 selecoes por chamada (apiKey na query; corpo JSON ate 64 KB). Mais que 50
    /// sao quebradas em chamadas. Um veredito por selecao, na ordem enviada; selecao ruim nunca derruba o lote.
    /// </summary>
    public async Task<IReadOnlyList<OiGrade>> GradeAsync(IReadOnlyList<OiSelecaoGrade> selecoes, CancellationToken ct = default)
    {
        var todas = new List<OiGrade>(selecoes.Count);
        foreach (var lote in selecoes.Chunk(MaxSelecoesGrade))
        {
            var corpo = JsonSerializer.Serialize(new { selections = lote }, JsonEnvio);
            var r = await EnviarAsync<OiRespostaGrade>(HttpMethod.Post, "settlements/grade", null, comChave: true, ct, corpoJson: corpo);
            todas.AddRange(r?.Grades ?? []);
        }
        return todas;
    }

    public const int MaxSelecoesGrade = 50;

    private static readonly JsonSerializerOptions JsonEnvio = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>URL do WebSocket com a chave (NUNCA logar: a chave vai na query).</summary>
    internal Uri UriWebSocket(string query)
        => new($"{_opcoes.BaseWs.TrimEnd('/')}?apiKey={Uri.EscapeDataString(_opcoes.ApiKey ?? "")}&{query}");

    private static string Rfc3339(DateTimeOffset t)
        => Uri.EscapeDataString(t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

    private Task<T?> GetAsync<T>(
        string rota, string? query, bool comChave, CancellationToken ct, Action<HttpResponseHeaders>? headers = null)
        => EnviarAsync<T>(HttpMethod.Get, rota, query, comChave, ct, headers);

    /// <summary>GET ou POST (corpo JSON recriado a cada tentativa). Erros e logs so com metodo + rota, nunca a query.</summary>
    private async Task<T?> EnviarAsync<T>(
        HttpMethod metodo, string rota, string? query, bool comChave, CancellationToken ct,
        Action<HttpResponseHeaders>? headers = null, string? corpoJson = null)
    {
        if (comChave && !TemChave)
            throw new OddsApiIoException("Feed:OddsApiIo:ApiKey nao configurada.");

        var tentativas = Math.Max(1, _opcoes.MaxTentativas);
        for (var tentativa = 1; ; tentativa++)
        {
            var partes = new List<string>(2);
            if (comChave) partes.Add($"apiKey={Uri.EscapeDataString(_opcoes.ApiKey!)}");
            if (!string.IsNullOrEmpty(query)) partes.Add(query);
            var uri = new Uri(BaseUri(), partes.Count > 0 ? $"{rota}?{string.Join('&', partes)}" : rota);

            using var http = _fabrica.CreateClient(NomeHttpClient);
            using var pedido = new HttpRequestMessage(metodo, uri);
            if (corpoJson is not null)
                pedido.Content = new StringContent(corpoJson, System.Text.Encoding.UTF8, "application/json");
            Interlocked.Increment(ref _requisicoes);

            HttpResponseMessage resposta;
            try
            {
                resposta = await http.SendAsync(pedido, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                // A mensagem do .NET nao traz a URL, mas embrulha so com a rota por garantia.
                if (tentativa < tentativas)
                {
                    await _esperar(Backoff(tentativa), ct);
                    continue;
                }
                throw new OddsApiIoException($"odds-api.io {metodo.Method} /{RotaSemQuery(rota)}: falha de rede/timeout apos {tentativa} tentativa(s).", interna: ex);
            }

            using (resposta)
            {
                LerCota(resposta.Headers);
                var status = resposta.StatusCode;

                if (status == HttpStatusCode.TooManyRequests || (int)status >= 500)
                {
                    if (tentativa < tentativas)
                    {
                        var espera = status == HttpStatusCode.TooManyRequests ? RetryAfter(resposta.Headers) ?? Backoff(tentativa) : Backoff(tentativa);
                        await _esperar(Limitar(espera), ct);
                        continue;
                    }
                    throw new OddsApiIoException(
                        $"odds-api.io {metodo.Method} /{RotaSemQuery(rota)}: HTTP {(int)status} apos {tentativa} tentativa(s).", status);
                }

                if (!resposta.IsSuccessStatusCode)
                    throw new OddsApiIoException($"odds-api.io {metodo.Method} /{RotaSemQuery(rota)}: HTTP {(int)status}.", status);

                headers?.Invoke(resposta.Headers);
                try
                {
                    await using var corpo = await resposta.Content.ReadAsStreamAsync(ct);
                    return await JsonSerializer.DeserializeAsync<T>(corpo, Json, ct);
                }
                catch (JsonException ex)
                {
                    throw new OddsApiIoException($"odds-api.io {metodo.Method} /{RotaSemQuery(rota)}: JSON inesperado.", interna: ex);
                }
            }
        }
    }

    /// <summary>Backoff exponencial: inicial x 2^(tentativa-1), limitado ao maximo.</summary>
    internal TimeSpan Backoff(int tentativa)
        => Limitar(TimeSpan.FromSeconds(Math.Max(0, _opcoes.BackoffInicialSegundos) * Math.Pow(2, tentativa - 1)));

    private TimeSpan Limitar(TimeSpan t)
    {
        var max = TimeSpan.FromSeconds(Math.Max(0, _opcoes.BackoffMaximoSegundos));
        return t < TimeSpan.Zero ? TimeSpan.Zero : t > max ? max : t;
    }

    /// <summary>Retry-After em segundos ou data HTTP; null se ausente.</summary>
    private TimeSpan? RetryAfter(HttpResponseHeaders h)
    {
        if (h.RetryAfter is not { } r) return null;
        if (r.Delta is { } d) return d;
        if (r.Date is { } data) return data - _relogio.GetUtcNow();
        return null;
    }

    private Uri BaseUri() => new(_opcoes.BaseApi.TrimEnd('/') + "/");

    // A chave vai na query: nunca loga a query, so a rota.
    internal static string RotaSemQuery(string caminho) => caminho.Split('?')[0];

    private void LerCota(HttpResponseHeaders h)
    {
        var atual = CotaAtual;
        var reset = h.TryGetValues("x-ratelimit-reset", out var r)
                    && DateTimeOffset.TryParse(r.FirstOrDefault(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dr)
            ? dr
            : atual?.Reset;
        Volatile.Write(ref _cota, new CotaOddsApiIo(
            Inteiro(h, "x-ratelimit-limit") ?? atual?.Limite,
            Inteiro(h, "x-ratelimit-remaining") ?? atual?.Restante,
            reset,
            _relogio.GetUtcNow(),
            Requisicoes));
    }

    private static int? Inteiro(HttpResponseHeaders h, string nome)
        => h.TryGetValues(nome, out var v)
           && decimal.TryParse(v.FirstOrDefault(), NumberStyles.Number, CultureInfo.InvariantCulture, out var n)
            ? (int)Math.Truncate(n)
            : null;
}
