using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.TheOddsApi;

/// <summary>
/// Cota da The Odds API lida dos headers da ultima resposta. Null = nao informado.
/// </summary>
/// <param name="Restante">x-requests-remaining (creditos restantes no periodo).</param>
/// <param name="Usadas">x-requests-used.</param>
/// <param name="UltimaChamada">x-requests-last (custo da ultima chamada).</param>
/// <param name="Em">Quando foi lida.</param>
public sealed record CotaTheOddsApi(int? Restante, int? Usadas, int? UltimaChamada, DateTimeOffset Em);

/// <summary>A API respondeu com erro (HTTP != 2xx, JSON inesperado) ou nao ha chave.</summary>
public sealed class TheOddsApiException : Exception
{
    public TheOddsApiException(string mensagem, Exception? interna = null) : base(mensagem, interna) { }
}

/// <summary>
/// Cliente HTTP puro da The Odds API v4: so GET, devolve DTOs. Nao conhece o dominio da casa nem o
/// banco. A chave vai na QUERY (apiKey): nenhuma mensagem/log leva a query (RotaSemQuery), e o
/// HttpClient nomeado e registrado sem os loggers do IHttpClientFactory (que logariam a URL inteira).
/// Singleton: o HttpClient vem do IHttpClientFactory a cada chamada.
/// </summary>
public sealed class TheOddsApiClient
{
    public const string NomeHttpClient = "the-odds-api";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _fabrica;
    private readonly TheOddsApiOpcoes _opcoes;
    private readonly TimeProvider _relogio;
    private CotaTheOddsApi? _cota;

    public TheOddsApiClient(IHttpClientFactory fabrica, IOptions<TheOddsApiOpcoes> opcoes, TimeProvider relogio)
    {
        _fabrica = fabrica;
        _opcoes = opcoes.Value;
        _relogio = relogio;
    }

    public bool TemChave => !string.IsNullOrWhiteSpace(_opcoes.ApiKey);

    /// <summary>Cota vista na ultima resposta; null antes da primeira chamada.</summary>
    public CotaTheOddsApi? CotaAtual => Volatile.Read(ref _cota);

    /// <summary>x-requests-remaining da ultima resposta; null se ainda nao houve chamada.</summary>
    public int? CotaRestante => CotaAtual?.Restante;

    /// <summary>
    /// GET /sports/?all=true: todos os sports, ativos ou nao (o chamador filtra por active). Nao gasta
    /// cota na The Odds API. Usado para descobrir os torneios ATP em andamento (chaves sazonais).
    /// </summary>
    public async Task<IReadOnlyList<OaSport>> SportsAsync(CancellationToken ct = default)
        => await GetAsync<List<OaSport>>("sports/", "all=true", ct) ?? [];

    /// <summary>
    /// GET /sports/{sport}/odds/?regions&amp;markets&amp;oddsFormat&amp;dateFormat=iso: odds dos jogos
    /// futuros (e dos em andamento, que o book fecha pelo inicio). Custo = mercados x regioes.
    /// </summary>
    public async Task<IReadOnlyList<OaEvento>> OddsAsync(string sport, CancellationToken ct = default)
        => await GetAsync<List<OaEvento>>(
            $"sports/{Uri.EscapeDataString(sport)}/odds/",
            $"regions={Uri.EscapeDataString(_opcoes.Regions)}&markets={Uri.EscapeDataString(_opcoes.Markets)}" +
            $"&oddsFormat={Uri.EscapeDataString(_opcoes.OddsFormat)}&dateFormat=iso", ct) ?? [];

    /// <summary>
    /// GET /sports/{sport}/scores/?daysFrom=1 (preparado, NAO usado): placares dos jogos recentes,
    /// para a liquidacao futura. Custo 2 com daysFrom.
    /// </summary>
    public async Task<IReadOnlyList<OaPlacarEvento>> PlacaresAsync(string sport, int diasAtras = 1, CancellationToken ct = default)
        => await GetAsync<List<OaPlacarEvento>>(
            $"sports/{Uri.EscapeDataString(sport)}/scores/",
            $"daysFrom={diasAtras.ToString(CultureInfo.InvariantCulture)}&dateFormat=iso", ct) ?? [];

    private async Task<T?> GetAsync<T>(string rota, string query, CancellationToken ct)
    {
        if (!TemChave)
            throw new TheOddsApiException("TheOddsApi:ApiKey nao configurada.");

        using var http = _fabrica.CreateClient(NomeHttpClient);
        var uri = new Uri(BaseUri(), $"{rota}?apiKey={Uri.EscapeDataString(_opcoes.ApiKey!)}&{query}");
        using var pedido = new HttpRequestMessage(HttpMethod.Get, uri);

        HttpResponseMessage resposta;
        try
        {
            resposta = await http.SendAsync(pedido, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            // A mensagem do .NET nao traz a URL, mas embrulha so com a rota por garantia.
            throw new TheOddsApiException($"The Odds API GET /{RotaSemQuery(rota)}: falha de rede ({ex.HttpRequestError}).", ex);
        }

        using (resposta)
        {
            LerCota(resposta.Headers);

            if (!resposta.IsSuccessStatusCode)
                throw new TheOddsApiException($"The Odds API GET /{RotaSemQuery(rota)}: HTTP {(int)resposta.StatusCode}.");

            try
            {
                await using var corpo = await resposta.Content.ReadAsStreamAsync(ct);
                return await JsonSerializer.DeserializeAsync<T>(corpo, Json, ct);
            }
            catch (JsonException ex)
            {
                throw new TheOddsApiException($"The Odds API GET /{RotaSemQuery(rota)}: JSON inesperado.", ex);
            }
        }
    }

    private Uri BaseUri() => new(_opcoes.BaseApi.TrimEnd('/') + "/");

    // A chave vai na query: nunca loga a query, so a rota.
    internal static string RotaSemQuery(string caminho) => caminho.Split('?')[0];

    private void LerCota(HttpResponseHeaders h)
    {
        var atual = CotaAtual;
        var cota = new CotaTheOddsApi(
            Inteiro(h, "x-requests-remaining") ?? atual?.Restante,
            Inteiro(h, "x-requests-used") ?? atual?.Usadas,
            Inteiro(h, "x-requests-last"),
            _relogio.GetUtcNow());
        Volatile.Write(ref _cota, cota);
    }

    // A API ja mandou a cota com casa decimal ("499.0"): aceita e trunca.
    private static int? Inteiro(HttpResponseHeaders h, string nome)
        => h.TryGetValues(nome, out var v)
           && decimal.TryParse(v.FirstOrDefault(), NumberStyles.Number, CultureInfo.InvariantCulture, out var n)
            ? (int)Math.Truncate(n)
            : null;
}
