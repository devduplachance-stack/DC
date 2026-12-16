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

/// <param name="AoVivo">
/// Mercado ao vivo (in-play): segue aberto depois do inicio do jogo enquanto o jogo estiver Live e o
/// mercado Open; a suspensao e o bloqueio. Opcional (aditivo): false = pre-jogo, fecha no inicio.
/// </param>
public sealed record Market(
    MarketId Id,
    FixtureId FixtureId,
    string Tipo,           // ex.: "1x2", "total_gols", "handicap_asiatico"
    string Nome,
    PriceState Estado,
    bool AoVivo = false);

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
/// <param name="AoVivo">
/// A selecao esta num mercado ao vivo de um jogo em andamento: o corte no inicio do jogo nao vale para
/// ela (vale o mercado aberto e o atraso de aceite ao vivo). Opcional (aditivo): false = pre-jogo.
/// </param>
/// <param name="Mandante">Nome do mandante no catalogo da casa (o bilhete congela no aceite). Opcional (aditivo).</param>
/// <param name="Visitante">Nome do visitante. Opcional (aditivo).</param>
/// <param name="Competicao">Nome da competicao (Fixture.Liga, ou o id dela). Opcional (aditivo).</param>
/// <param name="NomeMercado">Nome do mercado (Market.Nome, ex.: "Total de gols 2.5"). Opcional (aditivo).</param>
/// <param name="RotuloSelecao">Rotulo da selecao (Selection.Rotulo, ex.: "Mais de 2.5"). Opcional (aditivo).</param>
public sealed record SelectionLink(
    SelectionId SelectionId, MarketId MarketId, FixtureId FixtureId, DateTimeOffset? InicioJogo = null, bool AoVivo = false,
    string? Mandante = null, string? Visitante = null, string? Competicao = null,
    string? NomeMercado = null, string? RotuloSelecao = null);

/// <summary>Preco versionado. Version + AsOf permitem recusar aposta em odd vencida.</summary>
/// <param name="ProbabilidadeJusta">
/// Aditivo: probabilidade justa (sem margem) de onde a odd saiu, quando a fonte precifica (odds-api.io). Null nas
/// fontes que repassam a odd do provedor. Base do modelo do Criar aposta e da leitura de vazamento (CLV).
/// </param>
public sealed record Price(
    SelectionId SelectionId,
    decimal Odd,
    PriceState Estado,
    long Version,
    DateTimeOffset AsOf,
    decimal? ProbabilidadeJusta = null);
