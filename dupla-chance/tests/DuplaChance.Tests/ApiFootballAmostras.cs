namespace DuplaChance.Tests;

/// <summary>
/// Respostas no formato da API-Football v3 (envelope get/parameters/errors/results/paging/response,
/// campos e tipos como a API manda: odd e value em texto, referee "Nome, Pais", errors [] ou objeto).
/// Valores ilustrativos; a forma e a da documentacao oficial.
/// </summary>
internal static class ApiFootballAmostras
{
    public const string Fixtures = """
    {
      "get": "fixtures",
      "parameters": { "league": "71", "season": "2026", "next": "10", "timezone": "America/Sao_Paulo" },
      "errors": [],
      "results": 2,
      "paging": { "current": 1, "total": 1 },
      "response": [
        {
          "fixture": {
            "id": 1180501,
            "referee": "Wilton Pereira Sampaio, Brazil",
            "timezone": "America/Sao_Paulo",
            "date": "2026-12-06T16:00:00-03:00",
            "timestamp": 1796583600,
            "periods": { "first": null, "second": null },
            "venue": { "id": 204, "name": "Estádio do Maracanã", "city": "Rio de Janeiro, Rio de Janeiro" },
            "status": { "long": "Not Started", "short": "NS", "elapsed": null }
          },
          "league": {
            "id": 71, "name": "Serie A", "country": "Brazil",
            "logo": "https://media.api-sports.io/football/leagues/71.png",
            "flag": "https://media.api-sports.io/flags/br.svg",
            "season": 2026, "round": "Regular Season - 37"
          },
          "teams": {
            "home": { "id": 127, "name": "Flamengo", "logo": "https://media.api-sports.io/football/teams/127.png", "winner": null },
            "away": { "id": 121, "name": "Palmeiras", "logo": "https://media.api-sports.io/football/teams/121.png", "winner": null }
          },
          "goals": { "home": null, "away": null },
          "score": {
            "halftime": { "home": null, "away": null }, "fulltime": { "home": null, "away": null },
            "extratime": { "home": null, "away": null }, "penalty": { "home": null, "away": null }
          }
        },
        {
          "fixture": {
            "id": 1180502,
            "referee": null,
            "timezone": "America/Sao_Paulo",
            "date": "2026-12-06T18:30:00-03:00",
            "timestamp": 1796592600,
            "periods": { "first": null, "second": null },
            "venue": { "id": null, "name": null, "city": null },
            "status": { "long": "Not Started", "short": "NS", "elapsed": null }
          },
          "league": {
            "id": 71, "name": "Serie A", "country": "Brazil",
            "logo": "https://media.api-sports.io/football/leagues/71.png",
            "flag": "https://media.api-sports.io/flags/br.svg",
            "season": 2026, "round": "Regular Season - 37"
          },
          "teams": {
            "home": { "id": 126, "name": "Sao Paulo", "logo": "https://media.api-sports.io/football/teams/126.png", "winner": null },
            "away": { "id": 131, "name": "Corinthians", "logo": "https://media.api-sports.io/football/teams/131.png", "winner": null }
          },
          "goals": { "home": null, "away": null },
          "score": {
            "halftime": { "home": null, "away": null }, "fulltime": { "home": null, "away": null },
            "extratime": { "home": null, "away": null }, "penalty": { "home": null, "away": null }
          }
        }
      ]
    }
    """;

    /// <summary>
    /// /odds: o jogo 1180501 com Bet365 (id 8) completa e mais uma casa (Bwin, que deve ser ignorada);
    /// o 1180502 com Match Winner incompleto (sem "Away") e Both Teams Score; e um jogo que nao esta
    /// no /fixtures (ignorado).
    /// </summary>
    public const string Odds = """
    {
      "get": "odds",
      "parameters": { "league": "71", "season": "2026", "bookmaker": "8", "page": "1" },
      "errors": [],
      "results": 3,
      "paging": { "current": 1, "total": 1 },
      "response": [
        {
          "league": { "id": 71, "name": "Serie A", "country": "Brazil", "logo": "https://media.api-sports.io/football/leagues/71.png", "flag": "https://media.api-sports.io/flags/br.svg", "season": 2026 },
          "fixture": { "id": 1180501, "timezone": "UTC", "date": "2026-12-06T19:00:00+00:00", "timestamp": 1796583600 },
          "update": "2026-12-05T09:49:31+00:00",
          "bookmakers": [
            {
              "id": 8, "name": "Bet365",
              "bets": [
                { "id": 1, "name": "Match Winner", "values": [
                  { "value": "Home", "odd": "2.10" }, { "value": "Draw", "odd": "3.25" }, { "value": "Away", "odd": "3.60" } ] },
                { "id": 5, "name": "Goals Over/Under", "values": [
                  { "value": "Over 1.5", "odd": "1.36" }, { "value": "Under 1.5", "odd": "3.10" },
                  { "value": "Over 2.5", "odd": "2.05" }, { "value": "Under 2.5", "odd": "1.75" },
                  { "value": "Over 3.5", "odd": "3.75" }, { "value": "Under 3.5", "odd": "1.25" } ] },
                { "id": 6, "name": "Goals Over/Under First Half", "values": [
                  { "value": "Over 2.5", "odd": "6.50" }, { "value": "Under 2.5", "odd": "1.10" } ] },
                { "id": 8, "name": "Both Teams Score", "values": [
                  { "value": "Yes", "odd": "1.85" }, { "value": "No", "odd": "1.95" } ] },
                { "id": 12, "name": "Double Chance", "values": [
                  { "value": "Home/Draw", "odd": "1.28" }, { "value": "Home/Away", "odd": "1.33" }, { "value": "Draw/Away", "odd": "1.70" } ] },
                { "id": 10, "name": "Exact Score", "values": [ { "value": "1:0", "odd": "7.50" } ] }
              ]
            },
            {
              "id": 6, "name": "Bwin",
              "bets": [
                { "id": 1, "name": "Match Winner", "values": [
                  { "value": "Home", "odd": "9.99" }, { "value": "Draw", "odd": "9.99" }, { "value": "Away", "odd": "9.99" } ] }
              ]
            }
          ]
        },
        {
          "league": { "id": 71, "name": "Serie A", "country": "Brazil", "logo": "https://media.api-sports.io/football/leagues/71.png", "flag": "https://media.api-sports.io/flags/br.svg", "season": 2026 },
          "fixture": { "id": 1180502, "timezone": "UTC", "date": "2026-12-06T21:30:00+00:00", "timestamp": 1796592600 },
          "update": "2026-12-05T10:00:00+00:00",
          "bookmakers": [
            {
              "id": 8, "name": "Bet365",
              "bets": [
                { "id": 1, "name": "Match Winner", "values": [ { "value": "Home", "odd": "1.95" }, { "value": "Draw", "odd": "3.30" } ] },
                { "id": 8, "name": "Both Teams Score", "values": [ { "value": "Yes", "odd": "2.00" }, { "value": "No", "odd": "1.80" } ] }
              ]
            }
          ]
        },
        {
          "league": { "id": 71, "name": "Serie A", "country": "Brazil", "logo": "https://media.api-sports.io/football/leagues/71.png", "flag": "https://media.api-sports.io/flags/br.svg", "season": 2026 },
          "fixture": { "id": 999, "timezone": "UTC", "date": "2026-12-07T19:00:00+00:00", "timestamp": 1796670000 },
          "update": "2026-12-05T10:00:00+00:00",
          "bookmakers": [ { "id": 8, "name": "Bet365", "bets": [ { "id": 8, "name": "Both Teams Score", "values": [ { "value": "Yes", "odd": "2.00" }, { "value": "No", "odd": "1.80" } ] } ] } ]
        }
      ]
    }
    """;

    /// <summary>/odds/bets (recorte): os quatro tipos usados e um vizinho de nome parecido.</summary>
    public const string Bets = """
    {
      "get": "odds/bets", "parameters": [], "errors": [], "results": 5,
      "paging": { "current": 1, "total": 1 },
      "response": [
        { "id": 1, "name": "Match Winner" },
        { "id": 5, "name": "Goals Over/Under" },
        { "id": 6, "name": "Goals Over/Under First Half" },
        { "id": 8, "name": "Both Teams Score" },
        { "id": 12, "name": "Double Chance" }
      ]
    }
    """;

    public const string Bookmakers = """
    {
      "get": "odds/bookmakers", "parameters": [], "errors": [], "results": 3,
      "paging": { "current": 1, "total": 1 },
      "response": [ { "id": 1, "name": "10Bet" }, { "id": 6, "name": "Bwin" }, { "id": 8, "name": "Bet365" } ]
    }
    """;

    public static string Status(int usadas, int limite = 100) => $$"""
    {
      "get": "status", "parameters": [], "errors": [], "results": 1,
      "paging": { "current": 1, "total": 1 },
      "response": {
        "account": { "firstname": "Fulano", "lastname": "Teste", "email": "teste@example.com" },
        "subscription": { "plan": "Free", "end": "2027-01-01T00:00:00+00:00", "active": true },
        "requests": { "current": {{usadas}}, "limit_day": {{limite}} }
      }
    }
    """;

    /// <summary>/fixtures?ids=1180501: o jogo encerrado, com placar.</summary>
    public const string FixtureEncerrado = """
    {
      "get": "fixtures", "parameters": { "ids": "1180501" }, "errors": [], "results": 1,
      "paging": { "current": 1, "total": 1 },
      "response": [
        {
          "fixture": {
            "id": 1180501, "referee": "Wilton Pereira Sampaio, Brazil", "timezone": "America/Sao_Paulo",
            "date": "2026-12-06T16:00:00-03:00", "timestamp": 1796583600,
            "venue": { "id": 204, "name": "Estádio do Maracanã", "city": "Rio de Janeiro, Rio de Janeiro" },
            "status": { "long": "Match Finished", "short": "FT", "elapsed": 90 }
          },
          "league": { "id": 71, "name": "Serie A", "country": "Brazil", "logo": "https://media.api-sports.io/football/leagues/71.png", "flag": "https://media.api-sports.io/flags/br.svg", "season": 2026, "round": "Regular Season - 37" },
          "teams": {
            "home": { "id": 127, "name": "Flamengo", "logo": "https://media.api-sports.io/football/teams/127.png", "winner": true },
            "away": { "id": 121, "name": "Palmeiras", "logo": "https://media.api-sports.io/football/teams/121.png", "winner": false }
          },
          "goals": { "home": 2, "away": 1 }
        }
      ]
    }
    """;

    public const string Vazio = """
    { "get": "fixtures", "parameters": {}, "errors": [], "results": 0, "paging": { "current": 1, "total": 1 }, "response": [] }
    """;

    /// <summary>Erro de chave: HTTP 200 com "errors" como objeto (como a API faz).</summary>
    public const string ErroChave = """
    { "get": "status", "parameters": [], "errors": { "token": "Error/Missing application key. Go to https://www.api-football.com/documentation-v3 to learn how to get your API application key." }, "results": 0, "paging": { "current": 1, "total": 1 }, "response": [] }
    """;
}
