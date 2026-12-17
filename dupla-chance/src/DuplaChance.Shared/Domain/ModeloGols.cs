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

    // ===== ADITIVO (precificacao fiel, B1): mercados de gols derivados do placar final. Mesma funcao para PRECO
    // (soma de P(i,j) do modelo) e LIQUIDACAO (placar final): consistencia por construcao. =====

    /// <summary>Gols exatos: opcoes "0".."5" e "6+".</summary>
    public static readonly string[] OpcoesGolsExatos = ["0", "1", "2", "3", "4", "5", "6+"];

    /// <summary>Margem de vitoria: casa por 1, 2, 3+; empate; fora por 1, 2, 3+.</summary>
    public static readonly string[] OpcoesMargemVitoria = ["casa-1", "casa-2", "casa-3+", "empate", "fora-1", "fora-2", "fora-3+"];

    /// <summary>
    /// ADITIVO: 1x2 + total combinado ("resultado_total_{L}", L .5), opcoes "{casa|empate|fora}_{mais|menos}" (6 vias).
    /// Decidido pelo placar final; preco pela distribuicao conjunta do modelo (nunca o produto das duas probabilidades).
    /// </summary>
    public const string PrefixoResultadoTotal = "resultado_total_";

    public static readonly string[] OpcoesResultadoTotal = ["casa_mais", "casa_menos", "empate_mais", "empate_menos", "fora_mais", "fora_menos"];

    /// <summary>Placar exato publicado como mercado: grade 0..MaxPlacarGrade x 0..MaxPlacarGrade + "outro" (algum lado acima).</summary>
    public const int MaxPlacarGrade = 4;
    public const string OpcaoPlacarOutro = "outro";

    /// <summary>
    /// Desfecho de uma selecao de mercado DECIDIDO PELO PLACAR FINAL (superconjunto de <see cref="Desfecho"/>, que
    /// segue sendo o escopo do Criar Aposta). Null = tipo/opcao nao coberto ou nao decidivel so pelo placar.
    /// <list type="bullet">
    /// <item>"dupla_chance" 1x/12/x2; "empate_anula" casa/fora (empate devolve);</item>
    /// <item>"total_casa_{L}" / "total_fora_{L}" mais/menos (gols de um time; inteira devolve no empate da linha);</item>
    /// <item>"sem_sofrer_casa" / "sem_sofrer_fora" sim/nao (o time nao sofre gol);</item>
    /// <item>"par_impar" par/impar (0 gols = par); "gols_exatos" 0..5/6+; "faixa_gols" 0-1/2-3/4+;</item>
    /// <item>"margem_vitoria" casa-1/casa-2/casa-3+/empate/fora-1/fora-2/fora-3+;</item>
    /// <item>"times_marcam" ambos/so_casa/so_fora/nenhum;</item>
    /// <item>"hcp_europeu_{L}" casa/empate/fora (3 vias, L inteira do mandante: casa + L contra fora);</item>
    /// <item>"placar_exato" "{i}-{j}" ou "outro" (algum lado acima de MaxPlacarGrade);</item>
    /// <item>"resultado_total_{L}" casa_mais/casa_menos/empate_mais/empate_menos/fora_mais/fora_menos (1x2 + total, L .5).</item>
    /// </list>
    /// </summary>
    public static DesfechoPerna? DesfechoMercado(string tipo, string opcao, int casa, int fora)
    {
        if (Desfecho(tipo, opcao, casa, fora) is { } d) return d;
        var total = casa + fora;
        if (tipo.StartsWith("total_casa_", StringComparison.Ordinal) || tipo.StartsWith("total_fora_", StringComparison.Ordinal))
        {
            if (LinhaMeia(tipo["total_casa_".Length..]) is not { } l) return null;
            var margem = (tipo[6] == 'c' ? casa : fora) - l;
            return opcao switch { "mais" => PorMargem(margem), "menos" => PorMargem(-margem), _ => null };
        }
        if (tipo.StartsWith(PrefixoResultadoTotal, StringComparison.Ordinal))
        {
            // 1x2 + total combinado (so linha .5: sem push): "casa_mais" = mandante vence E mais de L gols.
            if (LinhaMeia(tipo[PrefixoResultadoTotal.Length..]) is not { } l || l == Math.Floor(l)) return null;
            var partes = opcao.Split('_');
            if (partes.Length != 2) return null;
            bool? resultado = partes[0] switch { "casa" => casa > fora, "empate" => casa == fora, "fora" => fora > casa, _ => null };
            bool? linha = partes[1] switch { "mais" => total > l, "menos" => total < l, _ => null };
            return resultado is { } r && linha is { } t ? De(r && t) : null;
        }
        if (tipo.StartsWith("hcp_europeu_", StringComparison.Ordinal))
        {
            if (!decimal.TryParse(tipo["hcp_europeu_".Length..], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var l) || l != decimal.Truncate(l)) return null;
            var dif = casa + (int)l - fora;
            return opcao switch { "casa" => De(dif > 0), "empate" => De(dif == 0), "fora" => De(dif < 0), _ => null };
        }
        return (tipo, opcao) switch
        {
            ("dupla_chance", "1x") => De(casa >= fora),
            ("dupla_chance", "12") => De(casa != fora),
            ("dupla_chance", "x2") => De(fora >= casa),
            ("empate_anula", "casa") => casa == fora ? DesfechoPerna.Devolve : De(casa > fora),
            ("empate_anula", "fora") => casa == fora ? DesfechoPerna.Devolve : De(fora > casa),
            ("sem_sofrer_casa", "sim") => De(fora == 0),
            ("sem_sofrer_casa", "nao") => De(fora > 0),
            ("sem_sofrer_fora", "sim") => De(casa == 0),
            ("sem_sofrer_fora", "nao") => De(casa > 0),
            ("par_impar", "par") => De(total % 2 == 0),
            ("par_impar", "impar") => De(total % 2 == 1),
            ("gols_exatos", "6+") => De(total >= 6),
            ("gols_exatos", _) when int.TryParse(opcao, NumberStyles.None, CultureInfo.InvariantCulture, out var g) && g <= 5 => De(total == g),
            ("faixa_gols", "0-1") => De(total <= 1),
            ("faixa_gols", "2-3") => De(total is 2 or 3),
            ("faixa_gols", "4+") => De(total >= 4),
            ("margem_vitoria", _) => MargemVitoria(opcao, casa - fora),
            ("times_marcam", "ambos") => De(casa > 0 && fora > 0),
            ("times_marcam", "so_casa") => De(casa > 0 && fora == 0),
            ("times_marcam", "so_fora") => De(casa == 0 && fora > 0),
            ("times_marcam", "nenhum") => De(total == 0),
            ("placar_exato", OpcaoPlacarOutro) => De(casa > MaxPlacarGrade || fora > MaxPlacarGrade),
            _ => null,
        };
    }

    private static DesfechoPerna? MargemVitoria(string opcao, int dif) => opcao switch
    {
        "empate" => De(dif == 0),
        "casa-1" => De(dif == 1),
        "casa-2" => De(dif == 2),
        "casa-3+" => De(dif >= 3),
        "fora-1" => De(dif == -1),
        "fora-2" => De(dif == -2),
        "fora-3+" => De(dif <= -3),
        _ => null,
    };

    /// <summary>
    /// Probabilidade JUSTA efetiva de uma selecao pelo modelo: P(ganha) / (1 - P(devolve)) (a odd justa de uma
    /// selecao que pode devolver e (1 - P(push)) / P(ganha)). Null se nao coberta.
    /// </summary>
    public static double? ProbabilidadeMercado(double[,] m, string tipo, string opcao)
    {
        if (DesfechoMercado(tipo, opcao, 0, 0) is null) return null;
        double ganha = 0, devolve = 0;
        for (var i = 0; i <= MaxGols; i++)
            for (var j = 0; j <= MaxGols; j++)
            {
                var d = DesfechoMercado(tipo, opcao, i, j);
                if (d == DesfechoPerna.Ganha) ganha += m[i, j];
                else if (d == DesfechoPerna.Devolve) devolve += m[i, j];
            }
        return devolve >= 1 ? 0 : ganha / (1 - devolve);
    }

    /// <summary>
    /// Primeiro (ou ultimo) time a marcar: com gols como processos de Poisson de taxa constante, dado que houve
    /// gol, cada gol e do mandante com probabilidade lambda_casa / (lambda_casa + lambda_fora), e o primeiro e o
    /// ultimo gol tem a mesma lei (reversibilidade). P(nenhum) = P(0-0) da matriz. Devolve (casa, nenhum, fora).
    /// </summary>
    public static (double Casa, double Nenhum, double Fora) PrimeiroAMarcar(double[,] m, ParametrosModeloGols p)
    {
        var nenhum = m[0, 0];
        var fracCasa = p.LambdaCasa / Math.Max(1e-12, p.LambdaCasa + p.LambdaFora);
        return ((1 - nenhum) * fracCasa, nenhum, (1 - nenhum) * (1 - fracCasa));
    }

    /// <summary>
    /// Primeiro/ultimo a marcar ("primeiro_marcar"/"ultimo_marcar" casa/nenhum/fora) quando o PLACAR FINAL decide:
    /// 0-0 (nenhum) ou so um time marcou. Com os dois marcando, null: precisa da ordem dos gols (liquidacao externa).
    /// </summary>
    public static DesfechoPerna? DesfechoPrimeiroUltimo(string opcao, int casa, int fora)
    {
        if (opcao is not ("casa" or "nenhum" or "fora")) return null;
        if (casa > 0 && fora > 0) return null;
        var vencedor = casa == 0 && fora == 0 ? "nenhum" : casa > 0 ? "casa" : "fora";
        return De(opcao == vencedor);
    }

    // ===== ADITIVO (Criar Aposta ampliado, B3): o same-game aceita TODO mercado que o modelo decide pelo placar final
    // (DesfechoMercado): dupla chance, empate anula, totais (do jogo e por time), ambas marcam, handicap (asiatico .5/inteiro
    // e europeu), placar exato (com "outro"), par/impar, gols exatos, faixa, margem de vitoria, quais times marcam, sem
    // sofrer gol. Fora: escanteios, cartoes, props, tempo, primeiro/ultimo a marcar (o placar final nao decide). =====

    /// <summary>A perna entra no same-game ampliado (decidida pelo placar final, linha inteira ou .5)?</summary>
    public static bool CobertaConjunta(string tipo, string opcao) => DesfechoMercado(tipo, opcao, 0, 0) is not null;

    /// <summary>
    /// <see cref="ProbabilidadeConjunta"/> com o escopo de <see cref="DesfechoMercado"/>: soma P(i,j) onde TODAS ganham,
    /// condicionada a nenhuma devolver. Null se alguma perna nao e coberta; 0 = incompativeis.
    /// </summary>
    public static double? ProbabilidadeConjuntaMercados(double[,] m, IReadOnlyList<(string Tipo, string Opcao)> pernas)
    {
        if (pernas.Count == 0 || pernas.Any(p => !CobertaConjunta(p.Tipo, p.Opcao))) return null;
        double todasGanham = 0, semPush = 0;
        for (var i = 0; i <= MaxGols; i++)
            for (var j = 0; j <= MaxGols; j++)
            {
                var algumaDevolve = false;
                var todas = true;
                foreach (var (tipo, opcao) in pernas)
                {
                    var d = DesfechoMercado(tipo, opcao, i, j)!.Value;
                    if (d == DesfechoPerna.Devolve) algumaDevolve = true;
                    if (d != DesfechoPerna.Ganha) todas = false;
                }
                if (!algumaDevolve) semPush += m[i, j];
                if (todas) todasGanham += m[i, j];
            }
        return semPush <= 0 ? 0 : todasGanham / semPush;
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
