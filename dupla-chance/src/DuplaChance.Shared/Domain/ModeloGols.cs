using System.Globalization;

namespace DuplaChance.Shared.Domain;

// ===== ADITIVO (Criar Aposta / same-game): modelo de gols puro, usado no preco (Ingestao) e na re-precificacao
// da liquidacao (Orquestrador). Sem I/O, sem relogio: so matematica. =====

/// <summary>
/// Parametros do modelo de gols (Poisson bivariado com a correcao de Dixon-Coles para placares baixos):
/// gols esperados do mandante e do visitante e rho (correlacao dos placares 0-0, 1-0, 0-1, 1-1).
/// </summary>
public sealed record ParametrosModeloGols(double LambdaCasa, double LambdaFora, double Rho);

/// <summary>Desfecho de uma perna num placar: ganha, perde ou devolve (push de linha inteira).</summary>
public enum DesfechoPerna { Ganha, Perde, Devolve }

/// <summary>
/// P(placar = i x j), i,j = 0..<see cref="MaxGols"/>, por enumeracao: Poisson(i; lambda_casa) x Poisson(j; lambda_fora)
/// x tau(i,j) de Dixon-Coles (tau = 1 - lc.lf.rho em 0-0; 1 + lc.rho em 0-1; 1 + lf.rho em 1-0; 1 - rho em 1-1; 1 no resto),
/// normalizada para somar 1 (a massa acima de 10 gols e desprezivel).
/// </summary>
public static class ModeloGols
{
    public const int MaxGols = 10;

    /// <summary>Faixa valida de rho para os parametros (tau nunca negativo).</summary>
    public static (double Min, double Max) FaixaRho(double lc, double lf)
        => (Math.Max(-1.0 / Math.Max(lc, 1e-9), -1.0 / Math.Max(lf, 1e-9)), Math.Min(1.0 / Math.Max(lc * lf, 1e-9), 1.0));

    public static double[,] Matriz(ParametrosModeloGols p)
    {
        var m = new double[MaxGols + 1, MaxGols + 1];
        var pc = Poisson(p.LambdaCasa);
        var pf = Poisson(p.LambdaFora);
        var soma = 0.0;
        for (var i = 0; i <= MaxGols; i++)
            for (var j = 0; j <= MaxGols; j++)
            {
                var tau = (i, j) switch
                {
                    (0, 0) => 1 - p.LambdaCasa * p.LambdaFora * p.Rho,
                    (0, 1) => 1 + p.LambdaCasa * p.Rho,
                    (1, 0) => 1 + p.LambdaFora * p.Rho,
                    (1, 1) => 1 - p.Rho,
                    _ => 1.0,
                };
                m[i, j] = Math.Max(0, pc[i] * pf[j] * tau);
                soma += m[i, j];
            }
        for (var i = 0; i <= MaxGols; i++)
            for (var j = 0; j <= MaxGols; j++)
                m[i, j] /= soma;
        return m;
    }

    private static double[] Poisson(double lambda)
    {
        var r = new double[MaxGols + 1];
        r[0] = Math.Exp(-lambda);
        for (var k = 1; k <= MaxGols; k++) r[k] = r[k - 1] * lambda / k;
        return r;
    }

    /// <summary>P(casa vence), P(empate), P(fora vence).</summary>
    public static (double Casa, double Empate, double Fora) Resultado(double[,] m)
    {
        double c = 0, e = 0, f = 0;
        for (var i = 0; i <= MaxGols; i++)
            for (var j = 0; j <= MaxGols; j++)
                if (i > j) c += m[i, j]; else if (i == j) e += m[i, j]; else f += m[i, j];
        return (c, e, f);
    }

    /// <summary>P(total de gols &gt; linha).</summary>
    public static double Mais(double[,] m, double linha)
    {
        double s = 0;
        for (var i = 0; i <= MaxGols; i++)
            for (var j = 0; j <= MaxGols; j++)
                if (i + j > linha) s += m[i, j];
        return s;
    }

    /// <summary>
    /// Desfecho de uma perna de PLACAR no placar i x j; null = mercado/opcao fora do Criar Aposta (escanteio,
    /// cartao, prop, dupla chance, linha de quarto...). Cobertos: "1x2" casa/empate/fora; "total_gols_{L}" mais/menos;
    /// "ambas_marcam" sim/nao; "handicap_{L}" casa/fora (L = linha do mandante); "placar_exato" "{i}-{j}".
    /// Linhas inteiras devolvem no empate da linha (push); linhas de quarto (.25/.75) nao entram.
    /// </summary>
    public static DesfechoPerna? Desfecho(string tipo, string opcao, int casa, int fora)
    {
        if (tipo.StartsWith("total_gols_", StringComparison.Ordinal))
        {
            if (LinhaMeia(tipo["total_gols_".Length..]) is not { } l) return null;
            var margem = (casa + fora) - l;
            return opcao switch { "mais" => PorMargem(margem), "menos" => PorMargem(-margem), _ => null };
        }
        if (tipo.StartsWith("handicap_", StringComparison.Ordinal))
        {
            if (LinhaMeia(tipo["handicap_".Length..]) is not { } l) return null;
            var margem = (casa - fora) + l;
            return opcao switch { "casa" => PorMargem(margem), "fora" => PorMargem(-margem), _ => null };
        }
        return (tipo, opcao) switch
        {
            ("1x2", "casa") => De(casa > fora),
            ("1x2", "empate") => De(casa == fora),
            ("1x2", "fora") => De(fora > casa),
            ("ambas_marcam", "sim") => De(casa > 0 && fora > 0),
            ("ambas_marcam", "nao") => De(casa == 0 || fora == 0),
            ("placar_exato", _) when PlacarExato(opcao) is { } p => De(p.Casa == casa && p.Fora == fora),
            _ => null,
        };
    }

    /// <summary>A perna entra no Criar Aposta (mercado coberto, opcao valida, linha inteira ou .5)?</summary>
    public static bool Coberta(string tipo, string opcao) => Desfecho(tipo, opcao, 0, 0) is not null;

    /// <summary>"2-1" -> (2, 1), 0..MaxGols; senao null.</summary>
    public static (int Casa, int Fora)? PlacarExato(string opcao)
    {
        var partes = opcao.Split('-');
        return partes.Length == 2
               && int.TryParse(partes[0], NumberStyles.None, CultureInfo.InvariantCulture, out var c)
               && int.TryParse(partes[1], NumberStyles.None, CultureInfo.InvariantCulture, out var f)
               && c <= MaxGols && f <= MaxGols
            ? (c, f) : null;
    }

    /// <summary>
    /// Probabilidade CONJUNTA das pernas (todas do mesmo jogo): soma P(i,j) nos placares em que TODAS ganham,
    /// condicionada a nenhuma devolver (como no preco justo de uma linha inteira sozinha: (1 - P(push)) / P(ganha)
    /// vira 1 / [P(ganha) / (1 - P(push))]). Null se alguma perna nao e coberta; 0 = pernas incompativeis.
    /// Nunca multiplica probabilidades/odds de pernas: a correlacao vem do placar.
    /// </summary>
    public static double? ProbabilidadeConjunta(double[,] m, IReadOnlyList<(string Tipo, string Opcao)> pernas)
    {
        if (pernas.Count == 0 || pernas.Any(p => !Coberta(p.Tipo, p.Opcao))) return null;
        double todasGanham = 0, semPush = 0;
        for (var i = 0; i <= MaxGols; i++)
            for (var j = 0; j <= MaxGols; j++)
            {
                var algumaDevolve = false;
                var todas = true;
                foreach (var (tipo, opcao) in pernas)
                {
                    var d = Desfecho(tipo, opcao, i, j)!.Value;
                    if (d == DesfechoPerna.Devolve) algumaDevolve = true;
                    if (d != DesfechoPerna.Ganha) todas = false;
                }
                if (!algumaDevolve) semPush += m[i, j];
                if (todas) todasGanham += m[i, j];
            }
        return semPush <= 0 ? 0 : todasGanham / semPush;
    }

    /// <summary>Odd base (antes do fator global): 1 / (P x (1 + margem)), truncada em 2 casas, nunca abaixo de 1,01.</summary>
    public static decimal OddComMargem(double probabilidade, decimal margem)
    {
        if (probabilidade <= 0) return 0m;
        var odd = 1m / ((decimal)probabilidade * (1m + margem));
        return Math.Max(1.01m, Math.Round(odd, 2, MidpointRounding.ToZero));
    }

    private static DesfechoPerna De(bool ganha) => ganha ? DesfechoPerna.Ganha : DesfechoPerna.Perde;

    private static DesfechoPerna PorMargem(double margem)
        => margem > 1e-9 ? DesfechoPerna.Ganha : margem < -1e-9 ? DesfechoPerna.Perde : DesfechoPerna.Devolve;

    /// <summary>Linha inteira ou .5 ("2.5", "-1.0", "+1"); quarto ou invalida -> null.</summary>
    private static double? LinhaMeia(string texto)
        => decimal.TryParse(texto, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var l)
           && l * 2 == decimal.Truncate(l * 2)
            ? (double)l : null;
}
