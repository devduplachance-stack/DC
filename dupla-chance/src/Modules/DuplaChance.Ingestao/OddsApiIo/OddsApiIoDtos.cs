using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DuplaChance.Ingestao.OddsApiIo;

// DTOs do JSON do odds-api.io v3 (https://docs.odds-api.io/llms-full.txt): so os campos que a casa usa,
// nomes como na API. Tudo o que a API pode omitir e nullable.

/// <summary>Slugs de esporte do odds-api.io (/sports) que a casa busca.</summary>
public static class SportsOddsApiIo
{
    public const string Futebol = "football";
    public const string Basquete = "basketball";
    public const string FutebolAmericano = "american-football";
    public const string Tenis = "tennis";
}

/// <summary>{name, slug} de sport/league.</summary>
public sealed record OiRef(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("slug")] string? Slug);

/// <summary>Item de GET /leagues?sport=.</summary>
public sealed record OiLiga(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("slug")] string? Slug,
    [property: JsonPropertyName("eventsCount")] int? EventsCount);

/// <summary>Item de GET /bookmakers (status ok | degraded | down, atualizado ~1x/min).</summary>
public sealed record OiCasa(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("active")] bool? Active,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("reason")] string? Reason);

/// <summary>Item de GET /events. status: pending | live | settled | cancelled. scores/clock: placar e relogio (ao vivo/final).</summary>
public sealed record OiEvento(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("home")] string? Home,
    [property: JsonPropertyName("away")] string? Away,
    [property: JsonPropertyName("date")] DateTimeOffset Date,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("sport")] OiRef? Sport,
    [property: JsonPropertyName("league")] OiRef? League,
    [property: JsonPropertyName("scores")] OiPlacar? Scores = null,
    [property: JsonPropertyName("clock")] OiRelogio? Clock = null,
    [property: JsonPropertyName("replacedBy")] long? ReplacedBy = null);

/// <summary>
/// scores de /events, /settlements e das mensagens score/status do WebSocket: home/away = placar de cabeca
/// (inclui prorrogacao, nunca penaltis; null num evento encerrado sem resultado) e periods: "p1".."pN" (o
/// periodo/SET so: no tenis, os GAMES daquele set), "ft" (fim do tempo regulamentar; tenis: SETS vencidos),
/// "ot" (apos prorrogacao), "ap" (apos penaltis), "currentgame" (pontos do game, tenis ao vivo). Valores dos
/// periodos guardados crus: "currentgame" pode vir como "15"/"A".
/// </summary>
public sealed record OiPlacar(
    [property: JsonPropertyName("home")] int? Home,
    [property: JsonPropertyName("away")] int? Away,
    [property: JsonPropertyName("periods")] Dictionary<string, JsonElement>? Periods)
{
    /// <summary>Par (home, away) inteiro de um periodo ("ft", "p1"...); null se ausente ou nao numerico.</summary>
    public (int Casa, int Fora)? Periodo(string chave)
    {
        if (Periods is null || !Periods.TryGetValue(chave, out var v) || v.ValueKind != JsonValueKind.Object) return null;
        return Int(v, "home") is { } c && Int(v, "away") is { } f ? (c, f) : null;
    }

    /// <summary>Sets/periodos "p1".."pN" em ordem (para no primeiro que faltar).</summary>
    public IReadOnlyList<(int Casa, int Fora)> PeriodosNumerados()
    {
        var r = new List<(int, int)>();
        for (var i = 1; Periodo($"p{i}") is { } p; i++) r.Add(p);
        return r;
    }

    private static int? Int(JsonElement o, string campo)
        => o.TryGetProperty(campo, out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out var n) ? n : null;
}

/// <summary>clock de /events/live e das mensagens score/status/clock: tempo jogado e se o relogio corre.</summary>
public sealed record OiRelogio(
    [property: JsonPropertyName("minute")] int? Minute,
    [property: JsonPropertyName("playedSeconds")] int? PlayedSeconds,
    [property: JsonPropertyName("period")] int? Period,
    [property: JsonPropertyName("running")] bool? Running,
    [property: JsonPropertyName("statusDetail")] string? StatusDetail);

/// <summary>
/// Mensagem do WebSocket wss://api.odds-api.io/v3/ws (doc api-reference/websocket). type: welcome | created |
/// updated | deleted | no_markets (canal odds, com seq e bookie; markets no formato de /odds) | score | status |
/// clock (por evento, SEM seq, nao replayados) | resync_required (reason) | replay_complete (outcome:
/// replayed | snapshot | resync_required | live; last_seq; through_seq). id vem como string ("63017989").
/// </summary>
public sealed record OiMensagemWs(
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("seq"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long? Seq,
    [property: JsonPropertyName("timestamp"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long? Timestamp,
    [property: JsonPropertyName("id"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long? Id,
    [property: JsonPropertyName("bookie")] string? Bookie,
    [property: JsonPropertyName("markets")] List<OiMercado>? Markets,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("date")] DateTimeOffset? Date,
    [property: JsonPropertyName("scores")] OiPlacar? Scores,
    [property: JsonPropertyName("clock")] OiRelogio? Clock,
    [property: JsonPropertyName("replacedBy"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long? ReplacedBy,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("outcome")] string? Outcome,
    [property: JsonPropertyName("last_seq"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long? LastSeq,
    [property: JsonPropertyName("bookmakers")] List<string>? Bookmakers,
    [property: JsonPropertyName("channels")] List<string>? Channels,
    [property: JsonPropertyName("market_filter")] List<string>? MarketFilter);

/// <summary>
/// Item de GET /odds e /odds/multi. bookmakers: objeto com o NOME da casa como chave ("Bet365",
/// "Betfair Exchange") e a lista de mercados dela. Casa "down" nem vem.
/// </summary>
public sealed record OiEventoOdds(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("home")] string? Home,
    [property: JsonPropertyName("away")] string? Away,
    [property: JsonPropertyName("date")] DateTimeOffset Date,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("sport")] OiRef? Sport,
    [property: JsonPropertyName("league")] OiRef? League,
    [property: JsonPropertyName("bookmakers")] Dictionary<string, List<OiMercado>>? Bookmakers);

/// <summary>Um mercado de uma casa: name exato de /markets ("ML", "Totals", "Double Chance"...).</summary>
public sealed record OiMercado(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("odds")] List<OiLinha>? Odds);

/// <summary>
/// Uma linha de odds. Os campos variam pelo shape do mercado: moneyline {home, draw?, away}; line
/// {hdp, home, away} ou {hdp, over, under}; yesno {yes, no}; Double Chance {home=1X, draw=12, away=X2}.
/// Exchange: layHome/layDraw/layAway/layOver/layUnder/layYes/layNo e depth* (liquidez no melhor preco).
/// Odds vem como string decimal ("2.10"); hdp como numero. Guardados crus e lidos por nome.
/// </summary>
public sealed class OiLinha
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Campos { get; set; }

    /// <summary>Numero do campo (string "2.10" ou numero 2.1); null se ausente ou invalido.</summary>
    public decimal? Numero(string campo)
    {
        if (Campos is null) return null;
        if (!Campos.TryGetValue(campo, out var v))
        {
            var kv = Campos.FirstOrDefault(x => string.Equals(x.Key, campo, StringComparison.OrdinalIgnoreCase));
            if (kv.Key is null) return null;
            v = kv.Value;
        }
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetDecimal(out var d) => d,
            JsonValueKind.String when decimal.TryParse(v.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
            _ => null,
        };
    }

    /// <summary>
    /// Linha (hdp). Metodo, nao propriedade: uma propriedade "Hdp" casaria com o campo "hdp" no binder do
    /// System.Text.Json (so leitura = descartado) e ele nao chegaria em Campos.
    /// </summary>
    public decimal? LinhaHdp() => Numero("hdp");

    /// <summary>Volume casado da linha no exchange (orderBook.marketMatched); null se o book nao veio ou nao traz.</summary>
    public decimal? Casado()
    {
        if (Campos is null || !Campos.TryGetValue("orderBook", out var ob) || ob.ValueKind != JsonValueKind.Object
            || !ob.TryGetProperty("marketMatched", out var mm))
            return null;
        return mm.ValueKind switch
        {
            JsonValueKind.Number when mm.TryGetDecimal(out var d) => d,
            JsonValueKind.String when decimal.TryParse(mm.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
            _ => null,
        };
    }

    /// <summary>Campo texto (ex.: "basis": rest_of_match | full_match no Spread de futebol ao vivo); null se ausente.</summary>
    public string? Texto(string campo)
        => Campos is not null && Campos.TryGetValue(campo, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public bool Tem(string campo) => Numero(campo) is not null;
}

/// <summary>Cota do odds-api.io lida dos headers x-ratelimit-* da ultima resposta. Null = nao informado.</summary>
public sealed record CotaOddsApiIo(int? Limite, int? Restante, DateTimeOffset? Reset, DateTimeOffset Em, int RequisicoesNoProcesso);

/// <summary>Selecao do POST /settlements/grade (campos da doc). Hdp: linha como servida (handicap = do mandante).</summary>
public sealed record OiSelecaoGrade(string Ref, long EventId, string Market, string? Side, decimal? Hdp = null, string? Label = null);

/// <summary>Veredito: result won|lost|void|half_won|half_lost|pending|ungradeable; reason; final.</summary>
public sealed record OiGrade(
    string? Ref, [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long? EventId, string? Result, string? Reason, bool Final,
    [property: System.Text.Json.Serialization.JsonPropertyName("replacedBy")] long? ReplacedBy = null);

public sealed record OiRespostaGrade(List<OiGrade>? Grades);
