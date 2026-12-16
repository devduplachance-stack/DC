namespace DuplaChance.Ingestao.Vitrine;

/// <summary>
/// Secao "Vitrine": ligas principais (menu "Ligas Populares" e base das Odds Turbinadas) e a promo de odds turbinadas.
/// </summary>
public sealed class VitrineOpcoes
{
    public const string Secao = "Vitrine";

    /// <summary>
    /// Whitelist ORDENADA de ligas de primeira linha, por sport_key do catalogo ("soccer_epl"); "*" no fim = prefixo
    /// ("tennis_atp_wimbledon*"). Null/vazio = a lista padrao (LigasPadrao). As demais ligas seguem na lista completa.
    /// </summary>
    public string[]? LigasPrincipais { get; set; }

    /// <summary>Boost da turbinada sobre a odd original do combo. &lt;= 1 desliga as turbinadas.</summary>
    public decimal FatorOddTurbinada { get; set; } = 1.15m;

    /// <summary>
    /// Hold alvo ANTES do boost: odd original = (1 - hold) / P(conjunta do modelo). 0,30 = a casa fica com 30% do
    /// valor esperado.
    /// </summary>
    public decimal HoldAlvoTurbinada { get; set; } = 0.30m;

    /// <summary>Piso do hold DEPOIS do boost: a odd turbinada nunca passa de (1 - piso) / P. A casa sempre mantem margem.</summary>
    public decimal HoldMinimoTurbinada { get; set; } = 0.15m;

    /// <summary>Hold alvo da aposta sugerida da pagina do jogo (sem boost): odd = (1 - hold) / P.</summary>
    public decimal HoldAlvoSugerida { get; set; } = 0.20m;

    /// <summary>Quantas turbinadas (uma por jogo, os jogos de destaque da whitelist).</summary>
    public int MaxTurbinadas { get; set; } = 4;

    /// <summary>Faixa da odd ORIGINAL do combo (atraente, sem virar loteria).</summary>
    public decimal OddMinimaCombo { get; set; } = 2.50m;
    public decimal OddMaximaCombo { get; set; } = 15m;

    /// <summary>
    /// Padrao: Premier League, LaLiga, Serie A, Bundesliga, Ligue 1, Champions, Europa League, Brasileirao, Libertadores;
    /// NBA; NFL; tenis: Grand Slams + ATP Masters 1000 (nomes do odds-api.io e da The Odds API).
    /// </summary>
    public static readonly string[] LigasPadrao =
    [
        "soccer_epl", "soccer_spain_la_liga", "soccer_italy_serie_a", "soccer_germany_bundesliga", "soccer_france_ligue_one",
        "soccer_uefa_champs_league", "soccer_uefa_europa_league", "soccer_brazil_campeonato", "soccer_conmebol_copa_libertadores",
        "basketball_nba",
        "americanfootball_nfl",
        // Grand Slams
        "tennis_atp_aus_open*", "tennis_atp_australian_open*", "tennis_atp_french_open*", "tennis_atp_roland_garros*",
        "tennis_atp_wimbledon*", "tennis_atp_us_open*",
        // ATP Masters 1000
        "tennis_atp_indian_wells*", "tennis_atp_miami*", "tennis_atp_monte_carlo*", "tennis_atp_madrid*", "tennis_atp_italian_open*",
        "tennis_atp_rome*", "tennis_atp_canadian_open*", "tennis_atp_canada*", "tennis_atp_toronto*", "tennis_atp_montreal*",
        "tennis_atp_cincinnati*", "tennis_atp_shanghai*", "tennis_atp_paris*",
    ];

    public IReadOnlyList<string> LigasEfetivas()
    {
        var conf = (LigasPrincipais ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).ToArray();
        return conf.Length > 0 ? conf : LigasPadrao;
    }

    /// <summary>Posicao da liga (sport_key) na whitelist; null = fora (nao e liga principal).</summary>
    public int? Posicao(string? sportKey)
    {
        if (string.IsNullOrWhiteSpace(sportKey)) return null;
        var ligas = LigasEfetivas();
        for (var i = 0; i < ligas.Count; i++)
        {
            var l = ligas[i];
            var ok = l.EndsWith('*')
                ? sportKey.StartsWith(l[..^1], StringComparison.OrdinalIgnoreCase)
                : string.Equals(sportKey, l, StringComparison.OrdinalIgnoreCase);
            if (ok) return i;
        }
        return null;
    }
}
