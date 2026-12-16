using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>
/// Esporte de um jogo, para o front (menu de esportes) e para o mapeador (mercados de cada esporte).
/// Sai do sport_key da The Odds API (prefixo "soccer_", "basketball_", "americanfootball_", "tennis_atp_"), que vai
/// no CompetitionId do jogo ("the-odds-api:basketball_nba"); o Fixture do Shared nao ganha campo.
/// Qualquer outro jogo (feed simulado, API-Football) e futebol.
/// </summary>
public static class Esportes
{
    public const string Futebol = "futebol";
    public const string Basquete = "basquete";
    public const string FutebolAmericano = "futebol-americano";
    /// <summary>Tenis: so ATP (sport_key "tennis_atp_*": ATP Tour e as chaves masculinas dos Grand Slams).</summary>
    public const string Tenis = "tenis";
    public const string PrefixoTenisAtp = "tennis_atp_";

    /// <summary>"basketball_nba" -> basquete; "americanfootball_nfl" -> futebol-americano; "tennis_atp_*" -> tenis; resto -> futebol.</summary>
    public static string DoSportKey(string? sportKey)
    {
        var s = sportKey?.Trim() ?? "";
        if (s.StartsWith("basketball_", StringComparison.OrdinalIgnoreCase)) return Basquete;
        if (s.StartsWith("americanfootball_", StringComparison.OrdinalIgnoreCase)) return FutebolAmericano;
        if (s.StartsWith(PrefixoTenisAtp, StringComparison.OrdinalIgnoreCase)) return Tenis;
        return Futebol;
    }

    /// <summary>Esporte pelo CompetitionId ("{fonte}:{sport_key}" na The Odds API).</summary>
    public static string DoJogo(Fixture jogo) => DoSportKey(SportKey(jogo));

    /// <summary>sport_key do catalogo pelo CompetitionId ("{fonte}:{sport_key}" -> "{sport_key}").</summary>
    public static string SportKey(Fixture jogo)
    {
        var c = jogo.CompetitionId ?? "";
        var i = c.IndexOf(':');
        return i >= 0 ? c[(i + 1)..] : c;
    }

    /// <summary>Esporte sem empate no resultado (moneyline de 2 vias: so Casa/Fora).</summary>
    public static bool SemEmpate(string esporte) => esporte is Basquete or FutebolAmericano or Tenis;

    /// <summary>Esporte de jogadores, nao de times: sem escudo (nem de time nem de liga).</summary>
    public static bool SemEscudo(string esporte) => esporte is Tenis;
}
