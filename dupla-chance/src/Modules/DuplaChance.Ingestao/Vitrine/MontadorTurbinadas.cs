using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.Vitrine;

/// <summary>Tetos de pagamento da casa (secao Risco, fonte unica) que as ofertas respeitam.</summary>
public sealed record TetosTurbinada(decimal OddMaximaPorSelecao, decimal TetoOddCombinada, decimal TetoRetornoPorBilhete)
{
    public static TetosTurbinada Da(IConfiguration? config) => new(
        config?.GetValue<decimal?>("Risco:OddMaximaPorSelecao") ?? 500m,
        config?.GetValue<decimal?>("Risco:TetoOddCombinada") ?? 1000m,
        config?.GetValue<decimal?>("Risco:TetoRetornoPorBilhete") ?? 50000m);
}

/// <summary>
/// Ofertas same-game A FAVOR DA CASA, por regra DETERMINISTICA sobre o book e o modelo de gols (futebol, pre-jogo):
/// <list type="bullet">
/// <item><b>Odds Turbinadas</b> (vitrine): um combo por jogo de destaque das ligas principais (ordem da whitelist, depois
/// inicio, depois id), ate Vitrine:MaxTurbinadas.</item>
/// <item><b>Aposta sugerida</b> (pagina do jogo): o mesmo tipo de combo, de qualquer jogo de futebol pre-jogo, sem boost.</item>
/// </list>
/// Pernas candidatas (abertas no book): favorito no 1x2, handicap -1.5 do favorito, mais de 1.5/2.5/3.5 gols, ambas
/// marcam (sim), favorito marca 2+ (total do time 1.5). No maximo uma por familia (resultado, gols, ambas, gols do
/// favorito), 2..4 pernas, sem perna redundante (implicada pelas outras). P = probabilidade CONJUNTA do modelo calibrado
/// no jogo (correlacao pelo placar, nunca produto de odds).
/// <para>Odd original = (1 - HoldAlvo) / P (turbinada: Vitrine:HoldAlvoTurbinada; sugerida: Vitrine:HoldAlvoSugerida), na
/// faixa [OddMinimaCombo, OddMaximaCombo]. Escolhido: o combo de MENOR P (maior odd) na faixa; empate pela ordem fixa.
/// Turbinada = original x Vitrine:FatorOddTurbinada, limitada para o hold pos-boost ficar &gt;= Vitrine:HoldMinimoTurbinada
/// e pelo teto da odd combinada (Risco:TetoOddCombinada). Odds arredondadas para BAIXO. Sem o fator global do admin:
/// o hold vale sobre a odd final.</para>
/// Id = hash do tipo + pernas + versoes dos precos + odds: preco mexeu, a oferta e outra (o aceite recusa "odd mudou").
/// </summary>
public sealed class MontadorTurbinadas : ITurbinadasPort, ISugestaoJogoPort
{
    private const string PrefixoTurbinada = "tb-";
    private const string PrefixoSugerida = "sg-";

    private readonly PriceBook _book;
    private readonly PriceBookOddsPort _odds;
    private readonly CriarApostaService _criarAposta;
    private readonly TimeProvider _relogio;
    private readonly VitrineOpcoes _opcoes;
    private readonly TetosTurbinada _tetos;

    public MontadorTurbinadas(PriceBook book, PriceBookOddsPort odds, CriarApostaService criarAposta, TimeProvider relogio,
        IOptions<VitrineOpcoes> opcoes, IConfiguration? config = null)
        : this(book, odds, criarAposta, relogio, opcoes.Value, TetosTurbinada.Da(config)) { }

    public MontadorTurbinadas(PriceBook book, PriceBookOddsPort odds, CriarApostaService criarAposta, TimeProvider relogio,
        VitrineOpcoes opcoes, TetosTurbinada tetos)
    {
        _book = book;
        _odds = odds;
        _criarAposta = criarAposta;
        _relogio = relogio;
        _opcoes = opcoes;
        _tetos = tetos;
    }

    public IReadOnlyList<OfertaTurbinada> Vigentes()
    {
        if (_opcoes.FatorOddTurbinada <= 1m) return [];
        var agora = _relogio.GetUtcNow();
        return _book.Listar()
            .Where(j => PreJogoFutebol(j, agora))
            .Select(j => (Jogo: j, Posicao: _opcoes.Posicao(Esportes.SportKey(j.Jogo))))
            .Where(x => x.Posicao is not null)
            .OrderBy(x => x.Posicao).ThenBy(x => x.Jogo.Jogo.Inicio).ThenBy(x => x.Jogo.Jogo.Id.Value, StringComparer.Ordinal)
            .Select(x => Oferta(x.Jogo, turbinada: true))
            .Where(o => o is not null)
            .Cast<OfertaTurbinada>()
            .Take(Math.Max(0, _opcoes.MaxTurbinadas))
            .ToList();
    }

    public OfertaTurbinada? Sugerida(FixtureId jogo)
        => _book.ObterJogo(jogo) is { } j && PreJogoFutebol(j, _relogio.GetUtcNow()) ? Oferta(j, turbinada: false) : null;

    /// <summary>Turbinada ou sugerida vigente pelo id (com os precos de agora); null = nao vale mais.</summary>
    public OfertaTurbinada? Vigente(string id)
    {
        if (id.StartsWith(PrefixoTurbinada, StringComparison.Ordinal))
            return Vigentes().FirstOrDefault(o => o.Id == id);
        if (!id.StartsWith(PrefixoSugerida, StringComparison.Ordinal)) return null;
        var agora = _relogio.GetUtcNow();
        return _book.Listar().Where(j => PreJogoFutebol(j, agora))
            .Select(j => Oferta(j, turbinada: false)).FirstOrDefault(o => o?.Id == id);
    }

    private static bool PreJogoFutebol(JogoNoBook j, DateTimeOffset agora)
        => j.Jogo.Status == FixtureStatus.Scheduled && j.Jogo.Inicio > agora && Esportes.DoJogo(j.Jogo) == Esportes.Futebol;

    private sealed record Candidata(int Familia, MarketId Mercado, SelectionId Selecao, string Tipo, string Opcao, decimal Odd,
        long Versao, string Rotulo);

    private OfertaTurbinada? Oferta(JogoNoBook jogo, bool turbinada)
    {
        var holdAlvo = turbinada ? _opcoes.HoldAlvoTurbinada : _opcoes.HoldAlvoSugerida;
        if (holdAlvo is <= 0m or >= 1m) return null;
        if (_criarAposta.Calibracao(jogo) is not { } cal) return null;
        var matriz = ModeloGols.Matriz(cal.Modelo);

        (IReadOnlyList<Candidata> Pernas, double P, decimal Odd)? melhor = null;
        foreach (var combo in Combos(Candidatas(jogo)))
        {
            if (Prob(matriz, combo) is not { } p || p <= 1e-6) continue;
            // Perna redundante (as outras ja a implicam): nao acrescenta nada ao combo.
            if (combo.Any(c => Prob(matriz, combo.Where(x => x != c).ToList()) is { } sem && sem - p < 0.005)) continue;
            var odd = Piso2((1m - holdAlvo) / (decimal)p);
            if (odd < _opcoes.OddMinimaCombo || odd > _opcoes.OddMaximaCombo || odd > _tetos.TetoOddCombinada) continue;
            if (melhor is null || p < melhor.Value.P - 1e-12) melhor = (combo, p, odd);
        }
        if (melhor is not { } m) return null;

        var prob = (decimal)m.P;
        var original = m.Odd;
        var final = original;
        var fator = 1m;
        if (turbinada)
        {
            fator = _opcoes.FatorOddTurbinada;
            var limiteHold = Piso2((1m - _opcoes.HoldMinimoTurbinada) / prob);
            final = Math.Min(Math.Min(Piso2(original * fator), limiteHold), _tetos.TetoOddCombinada);
            if (final <= original) return null; // sem espaco para turbinar mantendo o hold minimo
        }
        var hold = Math.Round(1m - prob * final, 4);
        var margem = Math.Round(1m / (prob * final) - 1m, 6);

        var pernas = m.Pernas.Select(c => new PernaTurbinada(jogo.Jogo.Id, c.Mercado, c.Selecao, c.Odd, c.Versao, c.Odd)).ToList();
        var tipo = turbinada ? "turbinada" : "sugerida";
        var chave = string.Join("|", pernas.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Selecao.Value}@{p.Versao}:{p.OddOriginal}")))
            + string.Create(CultureInfo.InvariantCulture, $"|{tipo}|{original}>{final}");
        var id = (turbinada ? PrefixoTurbinada : PrefixoSugerida)
            + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chave)))[..16].ToLowerInvariant();

        return new OfertaTurbinada(id, $"{jogo.Jogo.Mandante} x {jogo.Jogo.Visitante}",
            string.Join(" + ", m.Pernas.Select(c => c.Rotulo)), pernas, original, final, fator,
            Piso2(_tetos.TetoRetornoPorBilhete / final), cal.Modelo, Math.Round(prob, 6), margem, hold);
    }

    // Familias: 0 resultado (favorito / handicap do favorito), 1 gols do jogo, 2 ambas marcam, 3 gols do favorito.
    private List<Candidata> Candidatas(JogoNoBook jogo)
    {
        var r = new List<Candidata>();
        if (Mercado(jogo, "1x2") is not { } m1x2) return r;
        var abertas1x2 = Abertas(m1x2).ToList();
        var casa = abertas1x2.FirstOrDefault(c => c.Opcao == "casa");
        var fora = abertas1x2.FirstOrDefault(c => c.Opcao == "fora");
        if (casa is null || fora is null) return r;
        var favCasa = casa.Odd <= fora.Odd;
        var fav = favCasa ? casa : fora;
        r.Add(fav with { Familia = 0, Rotulo = $"{fav.Rotulo} vence" });

        // Handicap -1.5 do favorito (linha do mandante: -1.5 casa; +1.5 fora).
        var linhaHcp = favCasa ? -1.5m : 1.5m;
        if (jogo.Mercados.FirstOrDefault(x => x.Mercado.Tipo.StartsWith("handicap_", StringComparison.Ordinal)
                && Linha(x.Mercado.Tipo["handicap_".Length..]) == linhaHcp) is { } hcp
            && Abertas(hcp).FirstOrDefault(c => c.Opcao == (favCasa ? "casa" : "fora")) is { } h)
            r.Add(h with { Familia = 0, Rotulo = $"{fav.Rotulo} vence por 2+" });

        foreach (var l in new[] { "1.5", "2.5", "3.5" })
            if (Mercado(jogo, $"total_gols_{l}") is { } t && Abertas(t).FirstOrDefault(c => c.Opcao == "mais") is { } g)
                r.Add(g with { Familia = 1, Rotulo = $"Mais de {l} gols" });

        if (Mercado(jogo, "ambas_marcam") is { } am && Abertas(am).FirstOrDefault(c => c.Opcao == "sim") is { } btts)
            r.Add(btts with { Familia = 2, Rotulo = "Ambas marcam" });

        if (Mercado(jogo, $"total_{(favCasa ? "casa" : "fora")}_1.5") is { } tt && Abertas(tt).FirstOrDefault(c => c.Opcao == "mais") is { } fg)
            r.Add(fg with { Familia = 3, Rotulo = $"{fav.Rotulo} marca 2+" });
        return r;
    }

    private static MercadoNoBook? Mercado(JogoNoBook j, string tipo) => j.Mercados.FirstOrDefault(m => m.Mercado.Tipo == tipo);

    // Selecoes abertas do mercado, no preco OFERTADO (o que o cliente ve na lista), com a versao do preco.
    private IEnumerable<Candidata> Abertas(MercadoNoBook m)
    {
        if (!m.Aberto) yield break;
        foreach (var s in m.Selecoes)
        {
            if (_odds.Ofertar(s.Preco) is not { Estado: PriceState.Open } p || p.Odd <= 1m) continue;
            var id = s.Selecao.Id.Value;
            var opcao = id.StartsWith(m.Mercado.Id.Value + ":", StringComparison.Ordinal) ? id[(m.Mercado.Id.Value.Length + 1)..] : id;
            if (!ModeloGols.CobertaConjunta(m.Mercado.Tipo, opcao)) continue;
            yield return new Candidata(-1, m.Mercado.Id, s.Selecao.Id, m.Mercado.Tipo, opcao, p.Odd, p.Version, s.Selecao.Rotulo);
        }
    }

    /// <summary>Combinacoes de 2..4 pernas, no maximo uma por familia, em ordem deterministica.</summary>
    private static IEnumerable<IReadOnlyList<Candidata>> Combos(IReadOnlyList<Candidata> candidatas)
    {
        var porFamilia = candidatas.GroupBy(c => c.Familia).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
        IEnumerable<List<Candidata>> Rec(int i)
        {
            if (i == porFamilia.Count) { yield return []; yield break; }
            foreach (var resto in Rec(i + 1))
            {
                yield return resto;
                foreach (var c in porFamilia[i]) yield return [c, .. resto];
            }
        }
        return Rec(0).Where(c => c.Count is >= 2 and <= 4);
    }

    private static double? Prob(double[,] m, IReadOnlyList<Candidata> pernas)
        => ModeloGols.ProbabilidadeConjuntaMercados(m, pernas.Select(p => (p.Tipo, p.Opcao)).ToList());

    private static decimal? Linha(string texto)
        => decimal.TryParse(texto, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var l) ? l : null;

    private static decimal Piso2(decimal x) => Math.Floor(x * 100m) / 100m;
}
