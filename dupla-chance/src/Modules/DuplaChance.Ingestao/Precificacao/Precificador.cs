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
    /// <summary>Props de jogador (ciclo futuro): os mais soft, margem mais gorda da escada (~15-18%).</summary>
    Props,
    /// <summary>Empate anula (derivado do 1x2 justo): sem margem propria = a do 1x2.</summary>
    EmpateAnula,
    /// <summary>Placar exato (modelo de gols).</summary>
    PlacarExato,
    /// <summary>Exoticos de gols pelo modelo: total do time, sem sofrer gol, par/impar, gols exatos, faixa, margem, quem marca, 1o/ultimo a marcar.</summary>
    GolsDerivados,
    /// <summary>Mercados de tempo (1o/2o tempo, intervalo/final): varejo Shin, liquidados pelo grade. Secundarios: margem acima do jogo inteiro.</summary>
    Tempo,
    /// <summary>Handicap europeu (3 vias): varejo Shin, liquidado pelo placar.</summary>
    HandicapEuropeu,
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

    /// <summary>
    /// Margens SHARP padrao (nivel de varejo real; varejo = + PenalidadeVarejo). A prob. justa (de-vig sharp) continua
    /// a referencia; so a margem em cima muda. Escada coerente, do mais eficiente ao mais soft:
    /// <list type="number">
    /// <item>eficiente 7%: Vencedor 2 vias e Pontos/Games (tenis, NBA, NFL), um pouco mais finos que o 1x2;</item>
    /// <item>principal 8%: 1x2 (Dupla chance/Empate anula herdam), totais, handicap, ambas marcam;</item>
    /// <item>secundario 10%: mercados de tempo (1o/2o tempo, intervalo/final), mais gordos que o jogo inteiro;</item>
    /// <item>soft 12%: escanteios e cartoes;</item>
    /// <item>softest ~15-18% (16%): props de jogador. Quando o ciclo de props entrar, sao os mais gordos: sem concorrente
    /// sharp para ancorar e fluxo recreativo.</item>
    /// </list>
    /// Fora da escada: modelo de gols (placar exato 12%, derivados 10%) e handicap europeu 8%.
    /// </summary>
    public static readonly IReadOnlyDictionary<FamiliaMercado, decimal> MargensPadrao = new Dictionary<FamiliaMercado, decimal>
    {
        [FamiliaMercado.Resultado3Vias] = 0.08m,
        [FamiliaMercado.TotalGols] = 0.08m,
        [FamiliaMercado.AmbasMarcam] = 0.08m,
        [FamiliaMercado.Handicap] = 0.08m,
        [FamiliaMercado.Vencedor2Vias] = 0.07m,
        [FamiliaMercado.PontosGames] = 0.07m,
        [FamiliaMercado.Escanteios] = 0.12m,
        [FamiliaMercado.Cartoes] = 0.12m,
        [FamiliaMercado.Props] = 0.16m,
        [FamiliaMercado.PlacarExato] = 0.12m,
        [FamiliaMercado.GolsDerivados] = 0.10m,
        [FamiliaMercado.Tempo] = 0.10m,
        [FamiliaMercado.HandicapEuropeu] = 0.08m,
        // DuplaChance e EmpateAnula: sem entrada = a margem do Resultado3Vias (derivados do 1x2 justo).
    };

    /// <summary>Override da margem sharp por familia (nome do enum, ex.: "Escanteios": 0.08).</summary>
    public Dictionary<string, decimal> Margens { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Override da margem de varejo por familia (vale sobre margem + PenalidadeVarejo).</summary>
    public Dictionary<string, decimal> MargensVarejo { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Pontos somados a margem quando a ancora e de uma casa so (0.02 = +2 pontos).</summary>
    public decimal PenalidadeVarejo { get; set; } = 0.02m;

    public decimal OddMinima { get; set; } = 1.01m;

    /// <summary>De-vig das casas (Shin por padrao; Potencia ou Proporcional).</summary>
    public MetodoDevig MetodoDevig { get; set; } = MetodoDevig.Shin;

    /// <summary>
    /// Inclinacao favorito-azarao: margem da selecao = margem do tier + Coef x ln(0.5 / p). Em p = 0.5 nao muda nada;
    /// azarao paga mais (0.015: p = 0.10 ganha +2.4 pontos), favorito um pouco menos (p = 0.90: -0.9 ponto).
    /// 0 = margem plana. Piso: metade da margem do tier.
    /// </summary>
    public decimal CoefSkewFavoritoAzarao { get; set; } = 0.015m;
}

/// <summary>
/// Odd ofertada a partir da probabilidade justa (de-vigada), da familia do mercado e do tier da ancora.
/// Reutilizavel por qualquer fonte; hoje so a odds-api.io usa (as outras seguem com a odd do provedor).
/// </summary>
public interface IPrecificador
{
    /// <summary>Margem do tier (familia x tier): a que vale em p = 0.5.</summary>
    decimal Margem(FamiliaMercado familia, TierAncora tier);

    /// <summary>Margem da SELECAO: a do tier + a inclinacao favorito-azarao (decrescente em p).</summary>
    decimal MargemEfetiva(decimal probabilidadeJusta, FamiliaMercado familia, TierAncora tier);

    /// <summary>Odd ofertada BASE (antes do fator global): 1 / (p x (1 + margem efetiva)), 2 casas para baixo, minimo OddMinima.</summary>
    decimal Ofertar(decimal probabilidadeJusta, FamiliaMercado familia, TierAncora tier);

    /// <summary>Metodo de de-vig das casas.</summary>
    MetodoDevig Metodo { get; }
}

public sealed class Precificador : IPrecificador
{
    private readonly PrecificacaoOpcoes _o;

    public Precificador(IOptions<PrecificacaoOpcoes> opcoes) => _o = opcoes.Value;

    public decimal Margem(FamiliaMercado familia, TierAncora tier)
    {
        // Dupla chance: margem propria se configurada; senao a do 1x2 (mesmo tier).
        if (familia is FamiliaMercado.DuplaChance or FamiliaMercado.EmpateAnula && !Configurada(familia, tier))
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

    public MetodoDevig Metodo => _o.MetodoDevig;

    public decimal MargemEfetiva(decimal probabilidadeJusta, FamiliaMercado familia, TierAncora tier)
    {
        var tierMargem = Margem(familia, tier);
        if (_o.CoefSkewFavoritoAzarao == 0m || probabilidadeJusta <= 0m) return tierMargem;
        var p = Math.Clamp((double)probabilidadeJusta, 0.01, 0.99);
        var skew = _o.CoefSkewFavoritoAzarao * (decimal)Math.Log(0.5 / p);
        return Math.Max(tierMargem / 2m, tierMargem + skew);
    }

    public decimal Ofertar(decimal probabilidadeJusta, FamiliaMercado familia, TierAncora tier)
        => OddComMargem(probabilidadeJusta, MargemEfetiva(probabilidadeJusta, familia, tier), _o.OddMinima);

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
        if (tipo == "empate_anula") return FamiliaMercado.EmpateAnula;
        if (tipo == "placar_exato") return FamiliaMercado.PlacarExato;
        if (tipo.StartsWith("hcp_europeu_", StringComparison.Ordinal)) return FamiliaMercado.HandicapEuropeu;
        if (tipo.StartsWith("primeiro_tempo_", StringComparison.Ordinal) || tipo.StartsWith("segundo_tempo_", StringComparison.Ordinal)
            || tipo == "intervalo_final" || tipo.StartsWith("tempos_", StringComparison.Ordinal)) return FamiliaMercado.Tempo;
        if (tipo.StartsWith("total_casa_", StringComparison.Ordinal) || tipo.StartsWith("total_fora_", StringComparison.Ordinal)
            || tipo is "sem_sofrer_casa" or "sem_sofrer_fora" or "par_impar" or "gols_exatos" or "faixa_gols" or "margem_vitoria"
                or "times_marcam" or "primeiro_marcar" or "ultimo_marcar"
            || tipo.StartsWith("resultado_total_", StringComparison.Ordinal)) return FamiliaMercado.GolsDerivados;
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
