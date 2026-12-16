namespace DuplaChance.Ingestao.Precificacao;

/// <summary>Como tirar a margem (vig) de um vetor de odds/probabilidades implicitas de um mercado.</summary>
public enum MetodoDevig
{
    /// <summary>
    /// Shin (1991/1993): a margem vem de apostadores com informacao privilegiada (fracao z); o favorito-azarao
    /// sai corrigido (o azarao perde mais probabilidade que no proporcional). Padrao.
    /// </summary>
    Shin,
    /// <summary>Potencia: p_i = pi_i^k com k tal que a soma seja 1 (tambem corrige favorito-azarao).</summary>
    Potencia,
    /// <summary>Proporcional (multiplicativo): p_i = pi_i / soma. O metodo antigo.</summary>
    Proporcional,
}

/// <summary>
/// De-vig: probabilidades implicitas (pi_i = 1/odd_i, soma = 1 + overround) -> probabilidades justas (soma = alvo).
/// Funcoes puras, em double internamente. Mercados de selecoes que se sobrepoem (Dupla chance, alvo 2) nao tem
/// modelo de Shin/potencia: vao sempre pelo proporcional.
/// </summary>
public static class Devig
{
    /// <summary>Probabilidades justas a partir das odds (soma = alvo).</summary>
    public static IReadOnlyList<decimal> DeOdds(IReadOnlyList<decimal> odds, MetodoDevig metodo = MetodoDevig.Shin, decimal alvo = 1m)
        => Normalizar(odds.Select(o => o > 0m ? 1m / o : 0m).ToList(), metodo, alvo);

    /// <summary>Probabilidades justas a partir das probabilidades implicitas (qualquer soma &gt; 0).</summary>
    public static IReadOnlyList<decimal> Normalizar(IReadOnlyList<decimal> implicitas, MetodoDevig metodo = MetodoDevig.Shin, decimal alvo = 1m)
    {
        var pi = implicitas.Select(x => (double)x).ToArray();
        var soma = pi.Sum();
        if (soma <= 0) return implicitas;
        // Sem margem a tirar (soma <= 1: meio do exchange, por ex.) ou selecoes sobrepostas: proporcional.
        var p = alvo != 1m || soma <= 1.0 || pi.Length < 2 ? Proporcional(pi)
            : metodo switch
            {
                MetodoDevig.Shin => Shin(pi, out _),
                MetodoDevig.Potencia => Potencia(pi, out _),
                _ => Proporcional(pi),
            };
        return p.Select(x => (decimal)x * alvo).ToList();
    }

    public static double[] Proporcional(IReadOnlyList<double> pi)
    {
        var soma = pi.Sum();
        return pi.Select(x => x / soma).ToArray();
    }

    /// <summary>
    /// Shin: p_i(z) = (sqrt(z^2 + 4(1-z) pi_i^2 / S) - z) / (2(1-z)), S = soma de pi; z em [0,1) e a raiz de
    /// soma p_i(z) = 1 (soma p_i e decrescente em z; em z=0 vale sqrt(S) &gt;= 1). Bisseccao. Exige S &gt; 1.
    /// Referencia: Shin (1993), Jullien &amp; Salanie (1994); implementacao de referencia: pacote python "shin"
    /// (github.com/mberk/shin), cujo exemplo do README os testes reproduzem.
    /// </summary>
    public static double[] Shin(IReadOnlyList<double> pi, out double z)
    {
        var s = pi.Sum();
        if (s <= 1.0) { z = 0; return Proporcional(pi); }
        double Soma(double zz) => pi.Sum(x => P(x, zz, s));
        double lo = 0, hi = 1 - 1e-12;
        for (var i = 0; i < 200 && hi - lo > 1e-15; i++)
        {
            var meio = (lo + hi) / 2;
            if (Soma(meio) > 1) lo = meio; else hi = meio;
        }
        z = (lo + hi) / 2;
        var zf = z;
        var p = pi.Select(x => P(x, zf, s)).ToArray();
        var total = p.Sum(); // residuo numerico ~1e-15: fecha em 1 exato
        return p.Select(x => x / total).ToArray();

        static double P(double x, double z, double s) => (Math.Sqrt(z * z + 4 * (1 - z) * x * x / s) - z) / (2 * (1 - z));
    }

    /// <summary>Potencia: p_i = pi_i^k, k &gt;= 1 tal que soma = 1 (bisseccao em k). Exige S &gt; 1.</summary>
    public static double[] Potencia(IReadOnlyList<double> pi, out double k)
    {
        if (pi.Sum() <= 1.0) { k = 1; return Proporcional(pi); }
        double lo = 1, hi = 1;
        while (pi.Sum(x => Math.Pow(x, hi)) > 1 && hi < 1e6) hi *= 2;
        for (var i = 0; i < 200 && hi - lo > 1e-13; i++)
        {
            var meio = (lo + hi) / 2;
            if (pi.Sum(x => Math.Pow(x, meio)) > 1) lo = meio; else hi = meio;
        }
        k = (lo + hi) / 2;
        var kf = k;
        var p = pi.Select(x => Math.Pow(x, kf)).ToArray();
        var total = p.Sum();
        return p.Select(x => x / total).ToArray();
    }
}
