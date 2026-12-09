using DuplaChance.Ingestao.Escudos;

namespace DuplaChance.Ingestao.TheOddsApi;

/// <summary>Liga conhecida da The Odds API: como a casa exibe e onde buscar o badge.</summary>
/// <param name="SportKey">sport_key do provedor.</param>
/// <param name="Nome">Nome de exibicao (PT).</param>
/// <param name="Pais">Pais no formato do componente Bandeira do front; null = continental (sem bandeira).</param>
/// <param name="Slug">Chave do badge em /api/escudos/liga/{slug}.</param>
/// <param name="IdTheSportsDb">idLeague no TheSportsDB (lookupleague.php); null = busca pelo nome.</param>
/// <param name="BadgeUrlOverride">
/// URL fixa do badge: a origem baixa direto dela, sem lookup no TheSportsDB (o host tem de estar em
/// TheSportsDb:HostsImagem). Cache, gate e fallback seguem iguais; so muda de onde vem a imagem.
/// </param>
public sealed record LigaTheOddsApi(
    string SportKey, string Nome, string? Pais, string Slug, string? IdTheSportsDb, string? BadgeUrlOverride = null);

/// <summary>
/// Backbone de ligas da fonte The Odds API: mapa estatico sport_key -> liga. Jogo de sport fora do
/// mapa fica sem liga (o front agrupa em "Outros jogos"). Tambem e o gate dos badges de liga: so os
/// slugs daqui resolvem em /api/escudos/liga/{slug}.
/// Pais: no formato do componente Bandeira do front (Brasil, Inglaterra, França, Itália, Espanha);
/// continentais (Champions, Liga Europa) ficam null, sem bandeira.
/// Ids do TheSportsDB conferidos em lookupleague.php (2026-12-09), todos com strBadge.
/// </summary>
public static class LigasTheOddsApi
{
    // Badges das duas UEFA para FUNDO ESCURO (o front as desenha num circulo preto, ver EscudoLiga):
    // a arte oficial e branca (+ laranja na Liga Europa). As versoes do Wikimedia Commons sao as de fundo
    // claro (starball azul-marinho; trofeu e texto pretos) e somem no preto; nao ha versao clara la.
    // Por isso os arquivos fixos do TheSportsDB (strBadge de 4480 e 4481), conferidos 200 em 2026-12-09.
    // upload.wikimedia.org segue em TheSportsDb:HostsImagem para overrides futuros.
    public const string BadgeChampions =
        "https://r2.thesportsdb.com/images/media/league/badge/facv1u1742998896.png";
    public const string BadgeLigaEuropa =
        "https://r2.thesportsdb.com/images/media/league/badge/mlsr7d1718774547.png";

    public static readonly IReadOnlyList<LigaTheOddsApi> Todas =
    [
        new("soccer_uefa_champs_league", "Champions League", null, "champions-league", "4480", BadgeChampions),
        new("soccer_uefa_europa_league", "Liga Europa", null, "liga-europa", "4481", BadgeLigaEuropa),
        new("soccer_epl", "Premier League", "Inglaterra", "premier-league", "4328"),
        new("soccer_france_ligue_one", "Ligue 1", "França", "ligue-1", "4334"),
        new("soccer_italy_serie_a", "Serie A", "Itália", "serie-a-italia", "4332"),
        new("soccer_spain_la_liga", "LaLiga", "Espanha", "laliga", "4335"),
    ];

    private static readonly Dictionary<string, LigaTheOddsApi> PorSportKey =
        Todas.ToDictionary(l => l.SportKey, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, LigaTheOddsApi> PorSlugMapa =
        Todas.ToDictionary(l => l.Slug, StringComparer.Ordinal);

    public static LigaTheOddsApi? DoSport(string? sportKey)
        => sportKey is not null && PorSportKey.TryGetValue(sportKey.Trim(), out var l) ? l : null;

    public static LigaTheOddsApi? PorSlug(string? slug)
        => slug is not null && PorSlugMapa.TryGetValue(slug, out var l) ? l : null;
}

/// <summary>Gate dos badges de liga a partir do mapa da The Odds API.</summary>
public sealed class CatalogoLigasTheOddsApi : ICatalogoLigas
{
    public LigaParaEscudo? Buscar(string slug)
        => LigasTheOddsApi.PorSlug(slug) is { } l ? new LigaParaEscudo(l.Nome, l.IdTheSportsDb, l.BadgeUrlOverride) : null;
}
