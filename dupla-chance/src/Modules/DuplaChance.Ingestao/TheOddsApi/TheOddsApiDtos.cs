using System.Text.Json.Serialization;

namespace DuplaChance.Ingestao.TheOddsApi;

// DTOs do JSON da The Odds API v4: so os campos que a casa usa. Nomes em ingles, como na API.
// Tudo que a API pode omitir e nullable.

// ----- /sports (lista de sports; nao gasta cota) -----

/// <summary>
/// Um sport do provedor. Tenis: um sport_key por torneio ("tennis_atp_wimbledon"), active so durante o
/// torneio. has_outrights = mercado de campeao (futures), sem jogos.
/// </summary>
public sealed record OaSport(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("group")] string? Group,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("active")] bool Active,
    [property: JsonPropertyName("has_outrights")] bool HasOutrights);

// ----- /sports/{sport}/odds -----

/// <summary>Um evento (jogo) com as odds de cada casa. commence_time em ISO-8601 (dateFormat=iso).</summary>
public sealed record OaEvento(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sport_key")] string? SportKey,
    [property: JsonPropertyName("sport_title")] string? SportTitle,
    [property: JsonPropertyName("commence_time")] DateTimeOffset CommenceTime,
    [property: JsonPropertyName("home_team")] string HomeTeam,
    [property: JsonPropertyName("away_team")] string AwayTeam,
    [property: JsonPropertyName("bookmakers")] IReadOnlyList<OaBookmaker>? Bookmakers);

public sealed record OaBookmaker(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("last_update")] DateTimeOffset? LastUpdate,
    [property: JsonPropertyName("markets")] IReadOnlyList<OaMercado>? Markets);

/// <summary>key: "h2h", "totals", ...</summary>
public sealed record OaMercado(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("last_update")] DateTimeOffset? LastUpdate,
    [property: JsonPropertyName("outcomes")] IReadOnlyList<OaOutcome>? Outcomes);

/// <summary>
/// h2h: name = home_team / away_team / "Draw". totals: name = "Over" / "Under", com point (a linha).
/// price em decimal (oddsFormat=decimal).
/// </summary>
public sealed record OaOutcome(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("price")] decimal Price,
    [property: JsonPropertyName("point")] decimal? Point);

// ----- /sports/{sport}/scores (preparado, NAO usado: liquidacao futura) -----

public sealed record OaPlacarEvento(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sport_key")] string? SportKey,
    [property: JsonPropertyName("commence_time")] DateTimeOffset CommenceTime,
    [property: JsonPropertyName("completed")] bool Completed,
    [property: JsonPropertyName("home_team")] string HomeTeam,
    [property: JsonPropertyName("away_team")] string AwayTeam,
    [property: JsonPropertyName("scores")] IReadOnlyList<OaPlacar>? Scores,
    [property: JsonPropertyName("last_update")] DateTimeOffset? LastUpdate);

/// <summary>score chega como texto (ex.: "2").</summary>
public sealed record OaPlacar(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("score")] string? Score);
