namespace DuplaChance.Shared.Domain;

public sealed record Sport(string Id, string Nome);

public sealed record Competition(string Id, string Nome, string SportId, bool Ativa);

/// <summary>
/// Um jogo do catalogo. Os metadados depois de Status sao opcionais (null = o feed nao informou) e
/// espelham a resposta de GET /fixtures do API-Football, para a fonte real so preencher, sem
/// redesenhar o contrato. Nenhum deles entra em regra de aposta.
/// </summary>
/// <param name="Liga">league.name (ex.: "Serie A", "Premier League"; a fonte pode trocar pelo nome de exibicao).</param>
/// <param name="Pais">
/// league.country (o API-Football manda em ingles, ex.: "Brazil"; o feed simulado ja usa o nome de
/// exibicao, ex.: "Brasil"). Com Liga, a chave de agrupamento da vitrine.
/// </param>
/// <param name="Rodada">league.round (ex.: "Regular Season - 12"; o feed simulado usa "Rodada 12").</param>
/// <param name="LigaLogoUrl">league.logo (URL do escudo da liga).</param>
/// <param name="MandanteLogoUrl">teams.home.logo.</param>
/// <param name="VisitanteLogoUrl">teams.away.logo.</param>
/// <param name="Estadio">fixture.venue.name.</param>
/// <param name="Cidade">fixture.venue.city.</param>
/// <param name="Arbitro">
/// Nome do arbitro, de fixture.referee. O API-Football manda "Nome, Pais" num texto so (ex.:
/// "Anthony Taylor, England"): o nome e a parte antes da virgula.
/// </param>
/// <param name="ArbitroPais">
/// Nacionalidade do arbitro (ex.: "BRA", "ENG"): o que vem depois da virgula em fixture.referee,
/// quando houver.
/// </param>
public sealed record Fixture(
    FixtureId Id,
    string CompetitionId,
    string Mandante,
    string Visitante,
    DateTimeOffset Inicio,
    FixtureStatus Status,
    string? Liga = null,
    string? Pais = null,
    string? Rodada = null,
    string? LigaLogoUrl = null,
    string? MandanteLogoUrl = null,
    string? VisitanteLogoUrl = null,
    string? Estadio = null,
    string? Cidade = null,
    string? Arbitro = null,
    string? ArbitroPais = null);

public sealed record Market(
    MarketId Id,
    FixtureId FixtureId,
    string Tipo,           // ex.: "1x2", "total_gols", "handicap_asiatico"
    string Nome,
    PriceState Estado);

public sealed record Selection(
    SelectionId Id,
    MarketId MarketId,
    string Rotulo);        // ex.: "Mandante", "Mais de 2.5"

/// <summary>
/// Relacao autoritativa de uma selecao no catalogo da casa: o mercado e o jogo a que ela pertence.
/// Quem decide isso e a casa, nunca os ids que vieram do cliente.
/// </summary>
/// <param name="InicioJogo">
/// Inicio do jogo no catalogo da casa (Fixture.Inicio), para a aceitacao recusar aposta em jogo que ja
/// comecou. Opcional (aditivo): null = a fonte nao informou, e so a checagem do mercado vale.
/// </param>
public sealed record SelectionLink(SelectionId SelectionId, MarketId MarketId, FixtureId FixtureId, DateTimeOffset? InicioJogo = null);

/// <summary>Preco versionado. Version + AsOf permitem recusar aposta em odd vencida.</summary>
public sealed record Price(
    SelectionId SelectionId,
    decimal Odd,
    PriceState Estado,
    long Version,
    DateTimeOffset AsOf);
