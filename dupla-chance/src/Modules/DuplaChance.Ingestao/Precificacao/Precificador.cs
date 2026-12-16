using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.Precificacao;

/// <summary>Familia de mercado, para a margem. Sai do tipo da casa (<see cref="FamiliasMercado.DoTipo"/>).</summary>
public enum FamiliaMercado
{
    /// <summary>1x2 / 3 vias.</summary>
    Resultado3Vias,
    /// <summary>Dupla chance (base soma-2): por padrao, a mesma margem do 1x2.</summary>
    DuplaChance,
    /// <summary>Over/Under de gols.</summary>
    TotalGols,
    AmbasMarcam,
    /// <summary>Handicap de gols.</summary>
    Handicap,
    /// <summary>Moneyline de 2 vias (tenis, NBA, NFL).</summary>
    Vencedor2Vias,
    /// <summary>Totais e spreads de pontos/games (NBA, NFL, tenis).</summary>
    PontosGames,
    Escanteios,
    Cartoes,
    Props,
}

/// <summary>Qualidade da ancora da referencia sem vig: sharp (ON Sharp, Betfair liquido, mediana de 2+) ou varejo (1 casa so).</summary>
public enum TierAncora { Sharp, Varejo }

/// <summary>
/// "Precificacao": margem por familia de mercado e por tier da ancora. Margem sobre a probabilidade
/// justa: odd = 1 / (p x (1 + margem)). Varejo = margem da familia + PenalidadeVarejo, salvo override em
/// MargensVarejo. O fator global do admin NAO entra aqui: e aplicado depois, na oferta (IAjusteOddsPort).
/// </summary>
public sealed class PrecificacaoOpcoes
{
    public const string Secao = "Precificacao";

    public static readonly IReadOnlyDictionary<FamiliaMercado, decimal> MargensPadrao = new Dictionary<FamiliaMercado, decimal>
    {
        [FamiliaMercado.Resultado3Vias] = 0.06m,
        [FamiliaMercado.TotalGols] = 0.05m,
        [FamiliaMercado.AmbasMarcam] = 0.05m,
        [FamiliaMercado.Handicap] = 0.05m,
        [FamiliaMercado.Vencedor2Vias] = 0.05m,
        [FamiliaMercado.PontosGames] = 0.05m,
        [FamiliaMercado.Escanteios] = 0.09m,
        [FamiliaMercado.Cartoes] = 0.09m,
        [FamiliaMercado.Props] = 0.10m,
        // DuplaChance: sem entrada = a margem efetiva do Resultado3Vias (mesma margem, base soma-2).
    };

    /// <summary>Override da margem sharp por familia (nome do enum, ex.: "Escanteios": 0.08).</summary>
    public Dictionary<string, decimal> Margens { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Override da margem de varejo por familia (vale sobre margem + PenalidadeVarejo).</summary>
    public Dictionary<string, decimal> MargensVarejo { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Pontos somados a margem quando a ancora e de uma casa so (0.02 = +2 pontos).</summary>
    public decimal PenalidadeVarejo { get; set; } = 0.02m;

    public decimal OddMinima { get; set; } = 1.01m;
}

/// <summary>
/// Odd ofertada a partir da probabilidade justa (de-vigada), da familia do mercado e do tier da ancora.
/// Reutilizavel por qualquer fonte; hoje so a odds-api.io usa (as outras seguem com a odd do provedor).
/// </summary>
public interface IPrecificador
{
    /// <summary>Margem aplicada (familia x tier).</summary>
    decimal Margem(FamiliaMercado familia, TierAncora tier);

    /// <summary>Odd ofertada BASE (antes do fator global): 1 / (p x (1 + margem)), 2 casas para baixo, minimo OddMinima.</summary>
    decimal Ofertar(decimal probabilidadeJusta, FamiliaMercado familia, TierAncora tier);
}

public sealed class Precificador : IPrecificador
{
    private readonly PrecificacaoOpcoes _o;

    public Precificador(IOptions<PrecificacaoOpcoes> opcoes) => _o = opcoes.Value;

    public decimal Margem(FamiliaMercado familia, TierAncora tier)
    {
        // Dupla chance: margem propria se configurada; senao a do 1x2 (mesmo tier).
        if (familia == FamiliaMercado.DuplaChance && !Configurada(familia, tier))
            return Margem(FamiliaMercado.Resultado3Vias, tier);

        if (tier == TierAncora.Varejo && (_o.MargensVarejo ?? new()).TryGetValue(familia.ToString(), out var varejo))
            return Math.Max(0m, varejo);

        var sharp = (_o.Margens ?? new()).TryGetValue(familia.ToString(), out var m)
            ? m
            : PrecificacaoOpcoes.MargensPadrao.GetValueOrDefault(familia, 0.05m);
        return Math.Max(0m, sharp + (tier == TierAncora.Varejo ? _o.PenalidadeVarejo : 0m));
    }

    private bool Configurada(FamiliaMercado familia, TierAncora tier)
        => (_o.Margens ?? new()).ContainsKey(familia.ToString())
           || (tier == TierAncora.Varejo && (_o.MargensVarejo ?? new()).ContainsKey(familia.ToString()));

    public decimal Ofertar(decimal probabilidadeJusta, FamiliaMercado familia, TierAncora tier)
        => OddComMargem(probabilidadeJusta, Margem(familia, tier), _o.OddMinima);

    /// <summary>1 / (p x (1 + margem)), arredondada para BAIXO (a favor da casa) em 2 casas; minimo oddMinima.</summary>
    public static decimal OddComMargem(decimal p, decimal margem, decimal oddMinima = 1.01m)
        => p <= 0m ? oddMinima : Math.Max(oddMinima, Math.Round(1m / (p * (1m + margem)), 2, MidpointRounding.ToZero));
}

/// <summary>Tipo da casa ({tipo} do id do mercado) -> familia de margem.</summary>
public static class FamiliasMercado
{
    /// <param name="esporte">Esportes.*: handicap de basquete/futebol americano e spread de pontos (PontosGames).</param>
    public static FamiliaMercado DoTipo(string tipo, string? esporte = null)
    {
        if (tipo.StartsWith("handicap_", StringComparison.Ordinal) && !tipo.StartsWith("handicap_games_", StringComparison.Ordinal)
            && esporte is Esportes.Basquete or Esportes.FutebolAmericano)
            return FamiliaMercado.PontosGames;
        if (tipo == "1x2") return FamiliaMercado.Resultado3Vias;
        if (tipo == "dupla_chance") return FamiliaMercado.DuplaChance;
        if (tipo == "ambas_marcam") return FamiliaMercado.AmbasMarcam;
        if (tipo is "vencedor" or "vencedor_partida") return FamiliaMercado.Vencedor2Vias;
        if (tipo.StartsWith("escanteios_", StringComparison.Ordinal)) return FamiliaMercado.Escanteios;
        if (tipo.StartsWith("cartoes_", StringComparison.Ordinal)) return FamiliaMercado.Cartoes;
        if (tipo.StartsWith("prop_", StringComparison.Ordinal)) return FamiliaMercado.Props;
        if (tipo.StartsWith("total_gols_", StringComparison.Ordinal)) return FamiliaMercado.TotalGols;
        if (tipo.StartsWith("total_pontos_", StringComparison.Ordinal) || tipo.StartsWith("total_games_", StringComparison.Ordinal)
            || tipo.StartsWith("handicap_games_", StringComparison.Ordinal)) return FamiliaMercado.PontosGames;
        if (tipo.StartsWith("handicap_", StringComparison.Ordinal)) return FamiliaMercado.Handicap;
        return FamiliaMercado.Resultado3Vias;
    }
}
