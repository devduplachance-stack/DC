using DuplaChance.Ingestao.Precificacao;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>Nivel da hierarquia que ancorou a referencia sem vig de um mercado.</summary>
public enum NivelReferencia { Sharp, Exchange, Mediana, Unica }

/// <summary>
/// Cotacao de UMA casa para UM mercado (uma linha), ja validada pelo chamador (casa nao down/degradada,
/// odd nao velha, todas as selecoes com odd &gt; 1). Odds/Lay/Profundidade na ordem das selecoes do mercado.
/// </summary>
public sealed record CotacaoCasa(
    string Casa, IReadOnlyList<decimal> Odds, IReadOnlyList<decimal>? Lay = null, IReadOnlyList<decimal>? Profundidade = null,
    DateTimeOffset? AtualizadoEm = null);

/// <summary>Probabilidades sem vig (somam <c>Alvo</c>) e quem ancorou.</summary>
public sealed record Referencia(NivelReferencia Nivel, IReadOnlyList<string> Casas, IReadOnlyList<decimal> Probabilidades, DateTimeOffset? AtualizadoEm)
{
    /// <summary>Tier para a margem: sharp (ON Sharp, Betfair liquido, mediana de 2+) ou varejo (1 casa so).</summary>
    public TierAncora Tier => Nivel == NivelReferencia.Unica ? TierAncora.Varejo : TierAncora.Sharp;

    public string Fonte => $"{ReferenciaSemVig.Rotulo(Nivel)}({string.Join("+", Casas)})";
}

/// <summary>
/// Escolhe a referencia sem vig de um mercado pela hierarquia configurada (ReferenciaOpcoes): o primeiro
/// nivel que der resultado ancora. Funcao pura (sem log; quem chama loga a fonte de cada mercado).
/// <list type="number">
/// <item>sharp: a casa CasaSharp (ON Sharp, margem fixa) presente -> de-vig dela;</item>
/// <item>exchange: CasaExchange (Betfair Exchange) com preco LIQUIDO (back e lay em toda selecao, spread
/// lay/back-1 &lt;= SpreadMaximoExchange, depth &gt;= LiquidezMinimaExchange) -> de-vig do meio back/lay;</item>
/// <item>mediana: &gt;= MinCasasMediana casas (fora o sharp e o exchange) -> mediana, por selecao, das
/// probabilidades sem vig de cada uma, renormalizada;</item>
/// <item>unica: de-vig de uma casa so: CasaUnica (Bet365) se presente, senao a unica que sobrou.</item>
/// </list>
/// De-vig = normalizacao multiplicativa (1/odd)/soma, levada ao Alvo: 1 nos mercados de selecoes
/// exclusivas; 2 na Dupla chance (1X+12+X2 cobre cada resultado duas vezes).
/// </summary>
public static class ReferenciaSemVig
{
    public static Referencia? Escolher(
        IReadOnlyList<CotacaoCasa> cotacoes, ReferenciaOpcoes opcoes, IReadOnlyList<NivelReferencia> niveis, decimal alvo = 1m)
    {
        var validas = cotacoes.Where(c => c.Odds.Count >= 2 && c.Odds.All(o => o > 1m)).ToList();
        if (validas.Count == 0) return null;
        var n = validas[0].Odds.Count;
        validas = validas.Where(c => c.Odds.Count == n).ToList();

        bool E(CotacaoCasa c, string casa) => string.Equals(c.Casa, casa?.Trim(), StringComparison.OrdinalIgnoreCase);
        var livros = validas.Where(c => !E(c, opcoes.CasaSharp) && !E(c, opcoes.CasaExchange)).ToList();

        foreach (var nivel in niveis)
        {
            switch (nivel)
            {
                case NivelReferencia.Sharp when validas.FirstOrDefault(c => E(c, opcoes.CasaSharp)) is { } sharp:
                    return new(nivel, [sharp.Casa], DeVig(sharp.Odds, alvo), sharp.AtualizadoEm);

                case NivelReferencia.Exchange when validas.FirstOrDefault(c => E(c, opcoes.CasaExchange)) is { } ex
                                                   && PrecoLiquido(ex, opcoes) is { } meio:
                    return new(nivel, [ex.Casa], DeVig(meio, alvo), ex.AtualizadoEm);

                case NivelReferencia.Mediana when livros.Count >= Math.Max(2, opcoes.MinCasasMediana):
                {
                    var probs = livros.Select(c => DeVig(c.Odds, alvo)).ToList();
                    var medianas = Enumerable.Range(0, n).Select(i => Mediana(probs.Select(p => p[i]))).ToList();
                    return new(nivel, livros.Select(c => c.Casa).ToList(), Normalizar(medianas, alvo),
                        livros.Max(c => c.AtualizadoEm));
                }

                case NivelReferencia.Unica when livros.Count > 0:
                {
                    var unica = livros.FirstOrDefault(c => E(c, opcoes.CasaUnica)) ?? (livros.Count == 1 ? livros[0] : null);
                    if (unica is not null)
                        return new(nivel, [unica.Casa], DeVig(unica.Odds, alvo), unica.AtualizadoEm);
                    break;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Preco do exchange se liquido: meio de back e lay de cada selecao. Sem lay: so com ExigirLayExchange=false,
    /// e ai o back. Null = iliquido (cai para o proximo nivel).
    /// </summary>
    public static IReadOnlyList<decimal>? PrecoLiquido(CotacaoCasa ex, ReferenciaOpcoes o)
    {
        var temLay = ex.Lay is { } lay && lay.Count == ex.Odds.Count && lay.All(l => l > 1m);
        if (!temLay && o.ExigirLayExchange) return null;
        if (o.LiquidezMinimaExchange > 0m
            && (ex.Profundidade is not { } prof || prof.Count != ex.Odds.Count || prof.Any(p => p < o.LiquidezMinimaExchange)))
            return null;
        if (!temLay) return ex.Odds;

        var meio = new decimal[ex.Odds.Count];
        for (var i = 0; i < meio.Length; i++)
        {
            decimal back = ex.Odds[i], l = ex.Lay![i];
            if (l < back || l / back - 1m > o.SpreadMaximoExchange) return null;
            meio[i] = (back + l) / 2m;
        }
        return meio;
    }

    /// <summary>Rotulo de log/relatorio: sharp, exchange, mediana, varejo (o nivel "unica" = 1 casa so).</summary>
    public static string Rotulo(NivelReferencia n) => n == NivelReferencia.Unica ? "varejo" : n.ToString().ToLowerInvariant();

    /// <summary>Probabilidades sem vig: (1/odd) normalizadas para somar alvo.</summary>
    public static IReadOnlyList<decimal> DeVig(IReadOnlyList<decimal> odds, decimal alvo = 1m)
        => Normalizar(odds.Select(o => 1m / o).ToList(), alvo);

    private static IReadOnlyList<decimal> Normalizar(IReadOnlyList<decimal> p, decimal alvo)
    {
        var soma = p.Sum();
        return soma <= 0m ? p : p.Select(x => x / soma * alvo).ToList();
    }

    private static decimal Mediana(IEnumerable<decimal> valores)
    {
        var v = valores.OrderBy(x => x).ToList();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2m;
    }
}
