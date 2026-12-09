namespace DuplaChance.BackOffice;

/// <summary>
/// Fator de ajuste global das odds: multiplicador percentual com sinal sobre a odd base.
/// Positivo aumenta a odd (bom para o apostador); negativo aumenta a margem da casa.
/// </summary>
public static class FatorOdds
{
    /// <summary>Faixa travada (inclusiva), em pontos percentuais.</summary>
    public const decimal Minimo = -50m;
    public const decimal Maximo = 50m;

    /// <summary>Padrao: sem ajuste.</summary>
    public const decimal Padrao = 0m;

    /// <summary>
    /// odd_final = max(1.01, round(odd_base x (1 + fator/100), 2)).
    /// Fator 0 devolve a odd base intacta, e odd base &lt;= 1 (preco invalido, que a aceitacao recusa)
    /// tambem nao e mexida: o piso de 1.01 nao pode "consertar" um preco que nao deveria ser vendido.
    /// </summary>
    public static decimal Aplicar(decimal oddBase, decimal fatorPercentual)
    {
        if (fatorPercentual == 0m || oddBase <= 1m)
            return oddBase;
        return Math.Max(1.01m, Math.Round(oddBase * (1m + fatorPercentual / 100m), 2));
    }

    /// <summary>Motivo da recusa, ou null se o valor e aceito (dentro da faixa e com ate 2 casas).</summary>
    public static string? Validar(decimal fatorPercentual)
    {
        if (fatorPercentual < Minimo || fatorPercentual > Maximo)
            return $"fator fora da faixa permitida ({Minimo:0}% a +{Maximo:0}%)";
        if (decimal.Round(fatorPercentual, 2) != fatorPercentual)
            return "fator aceita no máximo 2 casas decimais";
        return null;
    }
}
