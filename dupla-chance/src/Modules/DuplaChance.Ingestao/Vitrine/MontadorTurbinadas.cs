using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.Vitrine;

/// <summary>Tetos de pagamento da casa (secao Risco, fonte unica) que a promo respeita.</summary>
public sealed record TetosTurbinada(decimal OddMaximaPorSelecao, decimal TetoOddCombinada, decimal TetoRetornoPorBilhete)
{
    public static TetosTurbinada Da(IConfiguration? config) => new(
        config?.GetValue<decimal?>("Risco:OddMaximaPorSelecao") ?? 500m,
        config?.GetValue<decimal?>("Risco:TetoOddCombinada") ?? 1000m,
        config?.GetValue<decimal?>("Risco:TetoRetornoPorBilhete") ?? 50000m);
}

/// <summary>
/// "Odds Turbinadas" (promo loss-leader), por regra DETERMINISTICA sobre o book, so com jogos pre-jogo das ligas
/// principais (Vitrine:LigasPrincipais) que estao no book (= em temporada). Jogos marcantes = ordem da whitelist, depois
/// o inicio, depois o id. Ofertas (cada uma so sai se tiver as pernas):
/// <list type="number">
/// <item>Simples "Favorito turbinado": o favorito (menor odd do resultado) do 1o jogo marcante;</item>
/// <item>Simples "Gols turbinados": Mais de 2.5 gols do jogo marcante seguinte (outro jogo);</item>
/// <item>Multipla "Combo de favoritos": o favorito de cada um dos N primeiros jogos marcantes;</item>
/// <item>Multipla "Gols em serie": Mais de 1.5 gols em N jogos marcantes de futebol.</item>
/// </list>
/// Odd turbinada = odd ofertada (ja com o fator global) x Vitrine:FatorOddTurbinada; na multipla o fator e repartido
/// pelas pernas (cada perna x fator^(1/N): a odd total sai a original x fator). Clampada nos tetos: por selecao
/// (Risco:OddMaximaPorSelecao) e odd combinada (Risco:TetoOddCombinada); arredondada para BAIXO (nunca passa do teto).
/// ValorMaximo = teto de retorno / odd turbinada. Id = hash das pernas + versoes + odds: preco mexeu, a oferta e outra.
/// </summary>
public sealed class MontadorTurbinadas : ITurbinadasPort
{
    private static readonly string[] TiposResultado = ["1x2", "vencedor", "vencedor_partida"];

    private readonly PriceBook _book;
    private readonly PriceBookOddsPort _odds;
    private readonly TimeProvider _relogio;
    private readonly VitrineOpcoes _opcoes;
    private readonly TetosTurbinada _tetos;

    public MontadorTurbinadas(PriceBook book, PriceBookOddsPort odds, TimeProvider relogio, IOptions<VitrineOpcoes> opcoes,
        IConfiguration? config = null)
        : this(book, odds, relogio, opcoes.Value, TetosTurbinada.Da(config)) { }

    public MontadorTurbinadas(PriceBook book, PriceBookOddsPort odds, TimeProvider relogio, VitrineOpcoes opcoes, TetosTurbinada tetos)
    {
        _book = book;
        _odds = odds;
        _relogio = relogio;
        _opcoes = opcoes;
        _tetos = tetos;
    }

    public OfertaTurbinada? Vigente(string id) => Vigentes().FirstOrDefault(o => o.Id == id);

    public IReadOnlyList<OfertaTurbinada> Vigentes()
    {
        var fator = _opcoes.FatorOddTurbinada;
        if (fator <= 1m) return [];
        var agora = _relogio.GetUtcNow();

        // Jogos marcantes: pre-jogo, liga principal, na ordem da whitelist > inicio > id.
        var jogos = _book.Listar()
            .Where(j => j.Jogo.Status == FixtureStatus.Scheduled && j.Jogo.Inicio > agora)
            .Select(j => (Jogo: j, Posicao: _opcoes.Posicao(Esportes.SportKey(j.Jogo))))
            .Where(x => x.Posicao is not null)
            .OrderBy(x => x.Posicao).ThenBy(x => x.Jogo.Jogo.Inicio).ThenBy(x => x.Jogo.Jogo.Id.Value, StringComparer.Ordinal)
            .Select(x => x.Jogo)
            .ToList();

        var favoritos = jogos.Select(j => Favorito(j)).Where(p => p is not null).Cast<Candidata>().ToList();
        var mais25 = jogos.Select(j => Opcao(j, "total_gols_2.5", "mais")).Where(p => p is not null).Cast<Candidata>().ToList();
        var mais15 = jogos.Select(j => Opcao(j, "total_gols_1.5", "mais")).Where(p => p is not null).Cast<Candidata>().ToList();

        var ofertas = new List<OfertaTurbinada?>();
        var favorito = favoritos.FirstOrDefault();
        if (favorito is not null)
            ofertas.Add(Montar("Favorito turbinado", $"{favorito.Rotulo} vence · {favorito.Descricao}", [favorito], fator));
        var gols = mais25.FirstOrDefault(c => c.Jogo != favorito?.Jogo) ?? mais25.FirstOrDefault();
        if (gols is not null)
            ofertas.Add(Montar("Gols turbinados", $"Mais de 2.5 gols · {gols.Descricao}", [gols], fator));
        var n = Math.Max(2, _opcoes.PernasMultiplaTurbinada);
        if (favoritos.Count >= 2)
            ofertas.Add(Montar("Combo de favoritos", "Os favoritos dos jogos de destaque", favoritos.Take(n).ToList(), fator));
        if (mais15.Count >= 2)
            ofertas.Add(Montar("Gols em série", "Mais de 1.5 gols nos jogos de destaque", mais15.Take(n).ToList(), fator));

        return ofertas.Where(o => o is not null).Cast<OfertaTurbinada>().DistinctBy(o => o.Id).ToList();
    }

    private sealed record Candidata(FixtureId Jogo, MarketId Mercado, SelectionId Selecao, decimal Odd, long Versao, string Rotulo, string Descricao);

    private static string DescricaoJogo(JogoNoBook j) => $"{j.Jogo.Mandante} x {j.Jogo.Visitante}";

    // Selecoes abertas de um mercado, no preco OFERTADO (com o fator global) e com odd >= a minima da promo.
    private IEnumerable<Candidata> Abertas(JogoNoBook j, MercadoNoBook m)
    {
        if (!m.Aberto) yield break;
        foreach (var s in m.Selecoes)
            if (_odds.Ofertar(s.Preco) is { Estado: PriceState.Open } p && p.Odd > 1m && p.Odd >= _opcoes.OddMinimaPernaTurbinada)
                yield return new Candidata(j.Jogo.Id, m.Mercado.Id, s.Selecao.Id, p.Odd, p.Version, s.Selecao.Rotulo, DescricaoJogo(j));
    }

    private Candidata? Favorito(JogoNoBook j)
    {
        var m = j.Mercados.FirstOrDefault(x => TiposResultado.Contains(x.Mercado.Tipo));
        return m is null ? null : Abertas(j, m).OrderBy(c => c.Odd).FirstOrDefault();
    }

    private Candidata? Opcao(JogoNoBook j, string tipo, string opcao)
    {
        var m = j.Mercados.FirstOrDefault(x => x.Mercado.Tipo == tipo);
        return m is null ? null : Abertas(j, m).FirstOrDefault(c => c.Selecao.Value.EndsWith($":{opcao}", StringComparison.Ordinal));
    }

    private static decimal Piso2(decimal x) => Math.Floor(x * 100m) / 100m;

    private OfertaTurbinada? Montar(string titulo, string criterio, IReadOnlyList<Candidata> pernas, decimal fator)
    {
        if (pernas.Count == 0 || pernas.Select(p => p.Jogo).Distinct().Count() != pernas.Count) return null;
        var original = pernas.Aggregate(1m, (t, p) => t * p.Odd);
        var teto = pernas.Count == 1 ? Math.Min(_tetos.OddMaximaPorSelecao, _tetos.TetoOddCombinada) : _tetos.TetoOddCombinada;
        if (original >= teto) return null; // sem espaco para turbinar dentro do teto

        // Fator por perna: o total sai a original x fator, limitado pelo teto da odd combinada.
        var fatorTotal = Math.Min(fator, teto / original);
        var fatorPerna = pernas.Count == 1 ? fatorTotal : (decimal)Math.Pow((double)fatorTotal, 1.0 / pernas.Count);
        // As N-1 primeiras pernas x fator^(1/N); a ultima fecha o alvo (original x fator). Tudo arredondado para BAIXO.
        var alvo = original * fatorTotal;
        var turbinadas = new List<PernaTurbinada>(pernas.Count);
        var produto = 1m;
        for (var i = 0; i < pernas.Count; i++)
        {
            var p = pernas[i];
            var odd = i < pernas.Count - 1 ? Piso2(p.Odd * fatorPerna) : Piso2(alvo / produto);
            odd = Math.Min(odd, _tetos.OddMaximaPorSelecao);
            produto *= odd;
            turbinadas.Add(new PernaTurbinada(p.Jogo, p.Mercado, p.Selecao, p.Odd, p.Versao, odd));
        }
        if (turbinadas.Any(t => t.OddTurbinada <= t.OddOriginal)) return null; // o arredondamento comeu o boost
        var total = turbinadas.Aggregate(1m, (t, p) => t * p.OddTurbinada);
        if (total > teto) return null;

        var chave = string.Join("|", turbinadas.Select(t => string.Create(CultureInfo.InvariantCulture,
            $"{t.Selecao.Value}@{t.Versao}:{t.OddOriginal}>{t.OddTurbinada}"))) + $"|{titulo}";
        var id = "tb-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chave)))[..16].ToLowerInvariant();
        return new OfertaTurbinada(id, titulo, criterio, turbinadas, Math.Round(original, 4), Math.Round(total, 4), fator,
            Piso2(_tetos.TetoRetornoPorBilhete / total));
    }
}
