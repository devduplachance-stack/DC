using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>
/// Esporte de um jogo, para o front (menu de esportes) e para o mapeador (mercados de cada esporte).
/// Sai do sport_key da The Odds API (prefixo "soccer_", "basketball_", "americanfootball_"), que vai
/// no CompetitionId do jogo ("the-odds-api:basketball_nba"); o Fixture do Shared nao ganha campo.
/// Qualquer outro jogo (feed simulado, API-Football) e futebol.
/// </summary>
public static class Esportes
{
    public const string Futebol = "futebol";
    public const string Basquete = "basquete";
    public const string FutebolAmericano = "futebol-americano";

    /// <summary>"basketball_nba" -> basquete; "americanfootball_nfl" -> futebol-americano; resto -> futebol.</summary>
    public static string DoSportKey(string? sportKey)
    {
        var s = sportKey?.Trim() ?? "";
        if (s.StartsWith("basketball_", StringComparison.OrdinalIgnoreCase)) return Basquete;
        if (s.StartsWith("americanfootball_", StringComparison.OrdinalIgnoreCase)) return FutebolAmericano;
        return Futebol;
    }

    /// <summary>Esporte pelo CompetitionId ("{fonte}:{sport_key}" na The Odds API).</summary>
    public static string DoJogo(Fixture jogo)
    {
        var c = jogo.CompetitionId ?? "";
        var i = c.IndexOf(':');
        return DoSportKey(i >= 0 ? c[(i + 1)..] : c);
    }

    /// <summary>Esporte sem empate no resultado (moneyline de 2 vias: so Casa/Fora).</summary>
    public static bool SemEmpate(string esporte) => esporte is Basquete or FutebolAmericano;
}
