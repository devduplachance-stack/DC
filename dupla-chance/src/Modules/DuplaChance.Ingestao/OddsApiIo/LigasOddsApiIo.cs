using System.Globalization;
using System.Text;
using DuplaChance.Ingestao.TheOddsApi;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>
/// Liga do odds-api.io ligada ao catalogo da casa. SportKey = sport_key do catalogo (LigasTheOddsApi), que
/// vai no CompetitionId do jogo e decide o esporte (Esportes.DoJogo), o nome/pais exibidos e o badge.
/// </summary>
public sealed record LigaResolvida(string SlugOddsApiIo, string SportKey, string Nome, string? Pais, string? SlugEscudo);

/// <summary>Resultado da resolucao de um esporte: o mapa slug -> liga e o que ficou sem par (para log).</summary>
public sealed record ResolucaoLigas(
    IReadOnlyDictionary<string, LigaResolvida> PorSlug,
    IReadOnlyList<string> CatalogoSemPar,
    IReadOnlyList<string> LigasIgnoradas);

/// <summary>
/// Mapa odds-api.io -> catalogo da casa (as competicoes de LigasTheOddsApi + ATP). Os slugs reais vem de
/// GET /leagues?sport= e sao resolvidos em tempo de execucao: liga do catalogo sem par em /leagues = log e
/// pula; liga do odds-api.io fora do catalogo = ignorada. Override por config (Feed:OddsApiIo:Ligas).
///
/// Candidatos: o 1o de cada um vem da doc quando ela o cita (exemplos de /events e a lista de ligas do
/// /outrights: england-premier-league, spain-laliga, italy-serie-a, germany-bundesliga, france-ligue-1,
/// england-championship, netherlands-eredivisie, portugal-liga-portugal, belgium-first-division-a,
/// turkiye-super-lig, scotland-premiership, international-clubs-uefa-champions/europa/conference-league,
/// usa-nba, usa-nfl). Os brasileiros, Grecia, Argentina, MLS, Libertadores e Sul-Americana NAO aparecem na
/// doc: sao palpites no mesmo padrao, a conferir com GET /api/backoffice/oddsapiio/diagnostico. O par tambem vale pelo NOME da liga em slug, entao "England - Premier League" casa com
/// "england-premier-league" mesmo que o slug mude.
/// Tenis: so ATP (slug/nome com "atp", sem challenger/itf/wta/duplas), sport_key "tennis_atp_{slug}", sem escudo.
/// </summary>
public static class LigasOddsApiIo
{
    // sport_key do catalogo -> (esporte odds-api.io, candidatos de slug).
    public static readonly IReadOnlyDictionary<string, (string Sport, string[] Slugs)> Candidatos =
        new Dictionary<string, (string, string[])>(StringComparer.OrdinalIgnoreCase)
        {
            ["soccer_epl"] = (SportsOddsApiIo.Futebol, ["england-premier-league"]),
            ["soccer_efl_champ"] = (SportsOddsApiIo.Futebol, ["england-championship"]),
            ["soccer_spain_la_liga"] = (SportsOddsApiIo.Futebol, ["spain-laliga", "spain-la-liga"]),
            ["soccer_italy_serie_a"] = (SportsOddsApiIo.Futebol, ["italy-serie-a"]),
            ["soccer_germany_bundesliga"] = (SportsOddsApiIo.Futebol, ["germany-bundesliga"]),
            ["soccer_france_ligue_one"] = (SportsOddsApiIo.Futebol, ["france-ligue-1"]),
            ["soccer_portugal_primeira_liga"] = (SportsOddsApiIo.Futebol, ["portugal-liga-portugal", "portugal-primeira-liga"]),
            ["soccer_netherlands_eredivisie"] = (SportsOddsApiIo.Futebol, ["netherlands-eredivisie"]),
            ["soccer_belgium_first_div"] = (SportsOddsApiIo.Futebol, ["belgium-first-division-a", "belgium-pro-league", "belgium-jupiler-pro-league"]),
            ["soccer_turkey_super_league"] = (SportsOddsApiIo.Futebol, ["turkiye-super-lig", "turkey-super-lig"]),
            ["soccer_spl"] = (SportsOddsApiIo.Futebol, ["scotland-premiership"]),
            ["soccer_greece_super_league"] = (SportsOddsApiIo.Futebol, ["greece-super-league", "greece-super-league-1"]),
            ["soccer_uefa_champs_league"] = (SportsOddsApiIo.Futebol,
                ["international-clubs-uefa-champions-league", "europe-uefa-champions-league", "uefa-champions-league"]),
            ["soccer_uefa_europa_league"] = (SportsOddsApiIo.Futebol,
                ["international-clubs-uefa-europa-league", "europe-uefa-europa-league", "uefa-europa-league"]),
            ["soccer_uefa_europa_conference_league"] = (SportsOddsApiIo.Futebol,
                ["international-clubs-uefa-conference-league", "europe-uefa-conference-league", "uefa-conference-league",
                 "uefa-europa-conference-league"]),
            ["soccer_brazil_campeonato"] = (SportsOddsApiIo.Futebol, ["brazil-brasileiro-serie-a", "brazil-serie-a", "brazil-brasileirao-serie-a"]),
            ["soccer_brazil_serie_b"] = (SportsOddsApiIo.Futebol, ["brazil-brasileiro-serie-b", "brazil-serie-b", "brazil-brasileirao-serie-b"]),
            ["soccer_brazil_copa_brasil"] = (SportsOddsApiIo.Futebol, ["brazil-copa-do-brasil", "brazil-copa-betano-do-brasil"]),
            // Copas nacionais e supercopas (slugs conferidos em GET /leagues?sport=football, 2026-12-17).
            ["soccer_spain_copa_del_rey"] = (SportsOddsApiIo.Futebol, ["spain-copa-del-rey"]),
            ["soccer_spain_supercopa"] = (SportsOddsApiIo.Futebol, ["spain-supercopa"]),
            ["soccer_fa_cup"] = (SportsOddsApiIo.Futebol, ["england-fa-cup"]),
            ["soccer_england_efl_cup"] = (SportsOddsApiIo.Futebol, ["england-efl-cup"]),
            ["soccer_italy_coppa_italia"] = (SportsOddsApiIo.Futebol, ["italy-coppa-italia"]),
            ["soccer_italy_supercoppa"] = (SportsOddsApiIo.Futebol, ["italy-super-cup"]),
            ["soccer_germany_dfb_pokal"] = (SportsOddsApiIo.Futebol, ["germany-dfb-pokal"]),
            ["soccer_portugal_taca_de_portugal"] = (SportsOddsApiIo.Futebol, ["portugal-taca-de-portugal"]),
            ["soccer_france_coupe_de_france"] = (SportsOddsApiIo.Futebol, ["france-coupe-de-france"]),
            ["soccer_argentina_primera_division"] = (SportsOddsApiIo.Futebol,
                ["argentina-liga-profesional", "argentina-primera-division", "argentina-liga-profesional-de-futbol"]),
            ["soccer_usa_mls"] = (SportsOddsApiIo.Futebol, ["usa-mls", "usa-major-league-soccer"]),
            ["soccer_conmebol_copa_libertadores"] = (SportsOddsApiIo.Futebol,
                ["international-clubs-copa-libertadores", "south-america-copa-libertadores", "conmebol-copa-libertadores"]),
            ["soccer_conmebol_copa_sudamericana"] = (SportsOddsApiIo.Futebol,
                ["international-clubs-copa-sudamericana", "south-america-copa-sudamericana", "conmebol-copa-sudamericana"]),
            ["basketball_nba"] = (SportsOddsApiIo.Basquete, ["usa-nba"]),
            ["americanfootball_nfl"] = (SportsOddsApiIo.FutebolAmericano, ["usa-nfl"]),
        };

    private static readonly string[] ForaDoAtp = ["challenger", "itf", "wta", "doubles", "duplas", "utr", "women", "exhibition", "mixed"];

    /// <summary>
    /// Resolve as ligas de um esporte. Ordem: override de config (slug -> sport_key do catalogo); candidato
    /// por slug; candidato pelo nome em slug; tenis ATP pela regra. Uma liga do catalogo casa com no maximo
    /// um slug (o primeiro candidato presente vence), salvo override explicito.
    /// </summary>
    public static ResolucaoLigas Resolver(string sport, IEnumerable<OiLiga> ligas, IReadOnlyDictionary<string, string>? overrides = null)
    {
        var porSlug = new Dictionary<string, LigaResolvida>(StringComparer.OrdinalIgnoreCase);
        var ignoradas = new List<string>();
        var lista = ligas.Where(l => !string.IsNullOrWhiteSpace(l.Slug)).ToList();
        var usados = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1) Overrides de config.
        foreach (var l in lista)
            if (overrides is not null && overrides.TryGetValue(l.Slug!, out var sk) && LigasTheOddsApi.DoSport(sk) is { } cat)
            {
                porSlug[l.Slug!] = Resolvida(l, cat);
                usados.Add(cat.SportKey);
            }

        // 2) Catalogo: por candidato de slug, depois pelo nome da liga em slug.
        foreach (var (sportKey, (esporte, candidatos)) in Candidatos)
        {
            if (!string.Equals(esporte, sport, StringComparison.OrdinalIgnoreCase) || usados.Contains(sportKey)) continue;
            var cat = LigasTheOddsApi.DoSport(sportKey)!;
            var achada = candidatos
                .Select(c => lista.FirstOrDefault(l => string.Equals(l.Slug, c, StringComparison.OrdinalIgnoreCase))
                             ?? lista.FirstOrDefault(l => string.Equals(Slug(l.Name), c, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(l => l is not null && !porSlug.ContainsKey(l.Slug!));
            if (achada is null) continue;
            porSlug[achada.Slug!] = Resolvida(achada, cat);
            usados.Add(sportKey);
        }

        // 3) Tenis: ATP pela regra.
        if (string.Equals(sport, SportsOddsApiIo.Tenis, StringComparison.OrdinalIgnoreCase))
            foreach (var l in lista.Where(l => !porSlug.ContainsKey(l.Slug!) && EAtp(l)))
            {
                var sportKey = SportKeyTenis(l.Slug!);
                porSlug[l.Slug!] = new LigaResolvida(l.Slug!, sportKey, NomeTenis(l), Pais: null, SlugEscudo: null);
            }

        foreach (var l in lista.Where(l => !porSlug.ContainsKey(l.Slug!)))
            ignoradas.Add(l.Slug!);

        var semPar = Candidatos
            .Where(kv => string.Equals(kv.Value.Sport, sport, StringComparison.OrdinalIgnoreCase) && !usados.Contains(kv.Key))
            .Select(kv => kv.Key)
            .ToList();
        return new ResolucaoLigas(porSlug, semPar, ignoradas);
    }

    private static LigaResolvida Resolvida(OiLiga l, LigaTheOddsApi cat)
        => new(l.Slug!, cat.SportKey, cat.Nome, cat.Pais, Esportes.SemEscudo(Esportes.DoSportKey(cat.SportKey)) ? null : cat.Slug);

    /// <summary>ATP de simples: "atp" no slug ou no nome, sem challenger/itf/wta/duplas.</summary>
    public static bool EAtp(OiLiga l)
    {
        var s = $"{l.Slug} {Slug(l.Name)}".ToLowerInvariant();
        var tokens = s.Split(['-', ' ', '_'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Contains("atp") && !ForaDoAtp.Any(f => tokens.Contains(f));
    }

    /// <summary>"atp-australian-open" -> "tennis_atp_australian_open" (prefixo que Esportes reconhece como tenis).</summary>
    public static string SportKeyTenis(string slug)
    {
        var resto = string.Join('_', slug.ToLowerInvariant().Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries).Where(t => t != "atp"));
        return Esportes.PrefixoTenisAtp + (resto.Length > 0 ? resto : "tour");
    }

    /// <summary>Nome do torneio: o nome do odds-api.io sem o prefixo de grupo ("ATP - Australian Open" -> "Australian Open").</summary>
    private static string NomeTenis(OiLiga l)
    {
        var nome = l.Name?.Trim() ?? "";
        var i = nome.LastIndexOf(" - ", StringComparison.Ordinal);
        var curto = i >= 0 ? nome[(i + 3)..].Trim() : nome;
        return curto.Length > 0 ? curto : LigasTheOddsApi.NomeTorneioAtp(SportKeyTenis(l.Slug ?? ""));
    }

    /// <summary>"England - Premier League" -> "england-premier-league" (sem acento, so letras/digitos e hifen).</summary>
    public static string Slug(string? nome)
    {
        if (string.IsNullOrWhiteSpace(nome)) return "";
        var sb = new StringBuilder();
        foreach (var ch in nome.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }
}
