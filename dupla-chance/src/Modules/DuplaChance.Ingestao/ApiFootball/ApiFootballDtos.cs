using System.Text.Json;
using System.Text.Json.Serialization;

namespace DuplaChance.Ingestao.ApiFootball;

// DTOs do JSON da API-Football v3: so os campos que a casa usa. Nomes em ingles, como na API, para o
// mapeamento ficar obvio. Tudo que a API pode mandar null e nullable.

/// <summary>
/// Envelope comum: { get, parameters, errors, results, paging, response }. "errors" chega como
/// [] quando nao ha erro e como objeto ({"token": "..."}) quando ha, por isso JsonElement.
/// </summary>
public sealed record AfEnvelope<T>(
    [property: JsonPropertyName("get")] string? Get,
    [property: JsonPropertyName("errors")] JsonElement Errors,
    [property: JsonPropertyName("results")] int Results,
    [property: JsonPropertyName("paging")] AfPaging? Paging,
    [property: JsonPropertyName("response")] T? Response);

public sealed record AfPaging(
    [property: JsonPropertyName("current")] int Current,
    [property: JsonPropertyName("total")] int Total);

// ----- /fixtures -----

public sealed record AfFixtureItem(
    [property: JsonPropertyName("fixture")] AfFixture Fixture,
    [property: JsonPropertyName("league")] AfLeague League,
    [property: JsonPropertyName("teams")] AfTeams Teams,
    [property: JsonPropertyName("goals")] AfGoals? Goals);

public sealed record AfFixture(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("referee")] string? Referee,
    [property: JsonPropertyName("timezone")] string? Timezone,
    [property: JsonPropertyName("date")] DateTimeOffset Date,
    [property: JsonPropertyName("timestamp")] long? Timestamp,
    [property: JsonPropertyName("venue")] AfVenue? Venue,
    [property: JsonPropertyName("status")] AfStatus? Status);

public sealed record AfVenue(
    [property: JsonPropertyName("id")] long? Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("city")] string? City);

/// <summary>short: NS, TBD, 1H, HT, 2H, ET, BT, P, SUSP, INT, FT, AET, PEN, PST, CANC, ABD, AWD, WO, LIVE.</summary>
public sealed record AfStatus(
    [property: JsonPropertyName("long")] string? Long,
    [property: JsonPropertyName("short")] string? Short,
    [property: JsonPropertyName("elapsed")] int? Elapsed);

public sealed record AfLeague(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("country")] string? Country,
    [property: JsonPropertyName("logo")] string? Logo,
    [property: JsonPropertyName("flag")] string? Flag,
    [property: JsonPropertyName("season")] int? Season,
    [property: JsonPropertyName("round")] string? Round);

public sealed record AfTeams(
    [property: JsonPropertyName("home")] AfTeam Home,
    [property: JsonPropertyName("away")] AfTeam Away);

public sealed record AfTeam(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("logo")] string? Logo);

public sealed record AfGoals(
    [property: JsonPropertyName("home")] int? Home,
    [property: JsonPropertyName("away")] int? Away);

// ----- /odds (pre-jogo; /odds/live tem formato e ids de aposta proprios) -----

public sealed record AfOddsItem(
    [property: JsonPropertyName("league")] AfLeague? League,
    [property: JsonPropertyName("fixture")] AfOddsFixture Fixture,
    [property: JsonPropertyName("update")] DateTimeOffset? Update,
    [property: JsonPropertyName("bookmakers")] IReadOnlyList<AfBookmakerOdds>? Bookmakers);

public sealed record AfOddsFixture(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("date")] DateTimeOffset? Date);

public sealed record AfBookmakerOdds(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("bets")] IReadOnlyList<AfBet>? Bets);

public sealed record AfBet(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("values")] IReadOnlyList<AfBetValue>? Values);

/// <summary>"value" e "odd" chegam como texto (ex.: "Home", "Over 2.5"; "1.85").</summary>
public sealed record AfBetValue(
    [property: JsonPropertyName("value")] JsonElement Value,
    [property: JsonPropertyName("odd")] string? Odd);

/// <summary>Item de /odds/bets e de /odds/bookmakers: { id, name }.</summary>
public sealed record AfIdNome(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string? Name);

// ----- /status (nao conta na cota) -----

public sealed record AfStatusConta(
    [property: JsonPropertyName("requests")] AfRequisicoes? Requests);

public sealed record AfRequisicoes(
    [property: JsonPropertyName("current")] int Current,
    [property: JsonPropertyName("limit_day")] int LimitDay);
