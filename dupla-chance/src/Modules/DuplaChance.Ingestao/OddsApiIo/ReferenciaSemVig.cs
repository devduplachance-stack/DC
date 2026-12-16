using DuplaChance.Ingestao.Precificacao;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>Nivel da hierarquia que ancorou a referencia sem vig de um mercado.</summary>
public enum NivelReferencia { Sharp, Exchange, Mediana, Unica }

/// <summary>
/// Cotacao de UMA casa para UM mercado (uma linha), ja validada pelo chamador (casa nao down/degradada,
/// odd nao velha, todas as selecoes com odd &gt; 1). Odds/Lay/Profundidade na ordem das selecoes do mercado.
/// </summary>
/// <param name="Profundidade">Tamanho disponivel no melhor BACK de cada selecao (depth{X}).</param>
/// <param name="ProfundidadeLay">Tamanho disponivel no melhor LAY de cada selecao (depthLay{X}).</param>
/// <param name="Casado">Volume ja casado no mercado/linha (orderBook.marketMatched), na moeda do exchange.</param>
public sealed record CotacaoCasa(
    string Casa, IReadOnlyList<decimal> Odds, IReadOnlyList<decimal>? Lay = null, IReadOnlyList<decimal>? Profundidade = null,
    DateTimeOffset? AtualizadoEm = null, IReadOnlyList<decimal>? ProfundidadeLay = null, decimal? Casado = null);

/// <summary>Probabilidades sem vig (somam <c>Alvo</c>) e quem ancorou.</summary>
public sealed record Referencia(NivelReferencia Nivel, IReadOnlyList<string> Casas, IReadOnlyList<decimal> Probabilidades, DateTimeOffset? AtualizadoEm)
{
    /// <summary>Tier para a margem: sharp (ON Sharp, Betfair liquido, mediana de 2+) ou varejo (1 casa so).</summary>
    public TierAncora Tier => TierForcado ?? (Nivel == NivelReferencia.Unica ? TierAncora.Varejo : TierAncora.Sharp);

    /// <summary>Tier imposto (ex.: 1x2 reconstruido da dupla chance nativa = varejo, qualquer que seja o nivel da DC).</summary>
    public TierAncora? TierForcado { get; init; }

    public string Fonte => $"{ReferenciaSemVig.Rotulo(Nivel)}({string.Join("+", Casas)})";
}

/// <summary>
/// Escolhe a referencia sem vig de um mercado pela hierarquia configurada (ReferenciaOpcoes): o primeiro
/// nivel que der resultado ancora. Funcao pura (sem log; quem chama loga a fonte de cada mercado).
/// <list type="number">
/// <item>sharp: a casa CasaSharp (ON Sharp, margem fixa) presente -> de-vig dela;</item>
/// <item>exchange: CasaExchange (Betfair Exchange) LIQUIDO (back e lay em toda selecao, spread lay/back-1 &lt;=
/// SpreadMaximoExchange e volume casado &gt;= LiquidezMinimaExchange) -> por selecao, o MEIO do melhor back e do
/// melhor lay ponderado pelo tamanho de cada lado (microprice, em probabilidade), normalizacao SIMPLES (sem Shin);</item>
/// <item>mediana: &gt;= MinCasasMediana casas (fora o sharp e o exchange) -> mediana, por selecao, das
/// probabilidades sem vig de cada uma, renormalizada;</item>
/// <item>unica: de-vig de uma casa so: CasaUnica (Bet365) se presente, senao a unica que sobrou.</item>
/// </list>
/// De-vig das CASAS = <see cref="Devig"/> pelo metodo configurado (Shin por padrao, inclusive a de varejo sozinha),
/// levado ao Alvo: 1 nos mercados de selecoes exclusivas; 2 na Dupla chance (1X+12+X2 cobre cada resultado duas
/// vezes: proporcional, que Shin nao se aplica a selecoes sobrepostas).
/// </summary>
public static class ReferenciaSemVig
{
    public static Referencia? Escolher(
        IReadOnlyList<CotacaoCasa> cotacoes, ReferenciaOpcoes opcoes, IReadOnlyList<NivelReferencia> niveis, decimal alvo = 1m,
        MetodoDevig metodo = MetodoDevig.Shin)
    {
        IReadOnlyList<decimal> DeVig(IReadOnlyList<decimal> odds, decimal a) => ReferenciaSemVig.DeVig(odds, a, metodo);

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
                                                   && ProbabilidadesExchange(ex, opcoes) is { } meio:
                    // Midpoint de exchange = mercado eficiente, sem margem de casa: normalizacao SIMPLES (Shin so em odd de casa;
                    // sobre o midpoint o z do Shin sai ~0, nao ha vies a corrigir).
                    return new(nivel, [ex.Casa], Devig.Normalizar(meio, MetodoDevig.Proporcional, alvo), ex.AtualizadoEm);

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
    /// Exchange LIQUIDO? Back e lay em toda selecao (sem lay: so com ExigirLayExchange=false), spread lay/back - 1
    /// &lt;= SpreadMaximoExchange em cada uma e volume casado (orderBook.marketMatched) &gt;= LiquidezMinimaExchange
    /// (sem o volume na resposta, com minimo &gt; 0: iliquido). Ex.: Ambas marcam com GBP 66 casados nao ancora.
    /// </summary>
    public static bool Liquido(CotacaoCasa ex, ReferenciaOpcoes o)
    {
        if (o.LiquidezMinimaExchange > 0m && (ex.Casado is not { } casado || casado < o.LiquidezMinimaExchange))
            return false;
        var temLay = ex.Lay is { } lay && lay.Count == ex.Odds.Count && lay.All(l => l > 1m);
        if (!temLay) return !o.ExigirLayExchange;
        for (var i = 0; i < ex.Odds.Count; i++)
        {
            decimal back = ex.Odds[i], l = ex.Lay![i];
            if (l < back || l / back - 1m > o.SpreadMaximoExchange) return false;
        }
        return true;
    }

    /// <summary>
    /// Probabilidades IMPLICITAS do exchange (antes de normalizar), se liquido; senao null. Por selecao, o meio do
    /// melhor back e do melhor lay em probabilidade, ponderado pelo tamanho (microprice: cada lado pesa pelo tamanho
    /// do OUTRO, entao o preco anda para o lado com menos dinheiro esperando):
    ///   p = (1/lay x tamanhoBack + 1/back x tamanhoLay) / (tamanhoBack + tamanhoLay).
    /// Sem os tamanhos: o meio simples (1/back + 1/lay) / 2. Sem lay (ExigirLayExchange=false): 1/back.
    /// </summary>
    public static IReadOnlyList<decimal>? ProbabilidadesExchange(CotacaoCasa ex, ReferenciaOpcoes o)
    {
        if (!Liquido(ex, o)) return null;
        if (ex.Lay is not { } lay || lay.Count != ex.Odds.Count || lay.Any(l => l <= 1m))
            return ex.Odds.Select(b => 1m / b).ToList();

        var p = new decimal[ex.Odds.Count];
        for (var i = 0; i < p.Length; i++)
        {
            decimal back = ex.Odds[i], l = lay[i];
            decimal? tb = ex.Profundidade is { } pb && pb.Count == p.Length ? pb[i] : null;
            decimal? tl = ex.ProfundidadeLay is { } pl && pl.Count == p.Length ? pl[i] : null;
            p[i] = tb is > 0m && tl is > 0m
                ? (1m / l * tb.Value + 1m / back * tl.Value) / (tb.Value + tl.Value)
                : (1m / back + 1m / l) / 2m;
        }
        return p;
    }

    /// <summary>Rotulo de log/relatorio: sharp, exchange, mediana, varejo (o nivel "unica" = 1 casa so).</summary>
    public static string Rotulo(NivelReferencia n) => n == NivelReferencia.Unica ? "varejo" : n.ToString().ToLowerInvariant();

    /// <summary>Probabilidades sem vig (somam alvo) pelo metodo (Shin por padrao).</summary>
    public static IReadOnlyList<decimal> DeVig(IReadOnlyList<decimal> odds, decimal alvo = 1m, MetodoDevig metodo = MetodoDevig.Shin)
        => Devig.DeOdds(odds, metodo, alvo);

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
