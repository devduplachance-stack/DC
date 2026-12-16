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
/// Ofertas same-game por regra DETERMINISTICA sobre o book e o modelo de gols (futebol, pre-jogo):
/// <list type="bullet">
/// <item><b>Odds Turbinadas</b> (vitrine, loss-leader): um combo por jogo de destaque das ligas principais (ordem da
/// whitelist, depois inicio, depois id), ate Vitrine:MaxTurbinadas.</item>
/// <item><b>Aposta sugerida</b> (pagina do jogo): o mesmo tipo de combo, de qualquer jogo de futebol pre-jogo, no preco
/// NORMAL do Criar aposta (sem boost): a casa ganha pela selecao + a margem de sempre.</item>
/// </list>
/// <para><b>Arquetipos</b> (variedade): favorito + over; handicap -1.5 do favorito + ambas marcam; favorito marca 2+ + over
/// (cada um com uma perna opcional). Cada jogo comeca por um arquetipo fixo (hash do id do jogo); na vitrine, prefere um
/// arquetipo ainda nao usado pelas ofertas anteriores. Dentro do arquetipo: a variante de MENOR P conjunta (long-shot)
/// cujo preco do Criar aposta esta em [OddMinimaCombo, OddMaximaCombo]. Pernas redundantes (implicadas) ficam de fora.</para>
/// <para><b>Preco</b>: "original" = a cotacao do Criar aposta das MESMAS pernas (CriarApostaService.Cotar: overround do
/// 1x2 + PontosMargem, com o fator global) - a referencia verdadeira, riscada. Turbinada = original x FatorOddTurbinada,
/// limitada por (1/P) x (1 + TetoGenerosidadeTurbinada) e pelo teto da odd combinada (Risco:TetoOddCombinada); sempre
/// ESTRITAMENTE acima do original (senao nao e boost: a variante nao sai). Odds arredondadas para BAIXO.</para>
/// Id = hash do tipo + pernas + versoes dos precos + odds: preco mexeu, a oferta e outra (o aceite recusa "odd mudou").
/// <para><b>Cache por ciclo</b>: turbinadas e a sugerida de CADA jogo sao calculadas uma vez por ciclo do book
/// (PriceBook.Ciclo, que sobe a cada mudanca publicada) e servidas da memoria; as rotas nao rodam o modelo. Com
/// aquecer=true (a API), o calculo roda logo depois de cada mudanca do book, fora da trava dele (ThreadPool); a
/// leitura de um ciclo ainda nao calculado calcula na hora (uma vez, sob trava propria).</para>
/// </summary>
public sealed class MontadorTurbinadas : ITurbinadasPort, ISugestaoJogoPort
{
    private const string PrefixoTurbinada = "tb-";
    private const string PrefixoSugerida = "sg-";

    /// <summary>Arquetipos: pernas obrigatorias (cada slot = alternativas) e opcionais.</summary>
    private sealed record Arquetipo(string Nome, string[][] Obrigatorias, string[][] Opcionais);

    private static readonly Arquetipo[] Arquetipos =
    [
        new("favorito + over", [["fav"], ["o25", "o35"]], [["btts"]]),
        new("handicap + ambas marcam", [["hcp"], ["btts"]], [["o35"]]),
        new("favorito marca 2+ + over", [["favGols"], ["o25", "o35"]], [["fav"]]),
    ];

    private readonly PriceBook _book;
    private readonly PriceBookOddsPort _odds;
    private readonly CriarApostaService _criarAposta;
    private readonly TimeProvider _relogio;
    private readonly VitrineOpcoes _opcoes;
    private readonly TetosTurbinada _tetos;

    private sealed record Retrato(long Ciclo, DateTimeOffset Calculado, IReadOnlyList<OfertaTurbinada> Turbinadas,
        IReadOnlyDictionary<FixtureId, OfertaTurbinada> Sugeridas);

    private readonly object _travaCalculo = new();
    private volatile Retrato? _retrato;
    private int _aquecimentoPendente;
    private long _recalculos;
    private long _recalculosSobDemanda;
    private readonly bool _aquecido;

    public MontadorTurbinadas(PriceBook book, PriceBookOddsPort odds, CriarApostaService criarAposta, TimeProvider relogio,
        IOptions<VitrineOpcoes> opcoes, IConfiguration? config = null, bool aquecer = false)
        : this(book, odds, criarAposta, relogio, opcoes.Value, TetosTurbinada.Da(config), aquecer) { }

    public MontadorTurbinadas(PriceBook book, PriceBookOddsPort odds, CriarApostaService criarAposta, TimeProvider relogio,
        VitrineOpcoes opcoes, TetosTurbinada tetos, bool aquecer = false)
    {
        _book = book;
        _odds = odds;
        _criarAposta = criarAposta;
        _relogio = relogio;
        _opcoes = opcoes;
        _tetos = tetos;
        _aquecido = aquecer;
        if (aquecer) _book.Mudou += _ => Aquecer();
    }

    /// <summary>Quantas vezes o modelo rodou (um calculo completo por ciclo do book). Diagnostico e testes.</summary>
    public long Recalculos => Interlocked.Read(ref _recalculos);

    /// <summary>
    /// Calculos disparados por uma LEITURA (request) por falta de retrato. Aquecido, so acontece se uma request chegar
    /// antes do primeiro pre-aquecimento terminar; o normal e 0.
    /// </summary>
    public long RecalculosSobDemanda => Interlocked.Read(ref _recalculosSobDemanda);

    /// <summary>Calcula agora, se o retrato estiver vencido (startup e testes). Nunca chamado por request.</summary>
    public void PreAquecer() => Recalcular(sobDemanda: false);

    private TimeSpan Intervalo => TimeSpan.FromSeconds(Math.Max(0, _opcoes.IntervaloMinimoRecalculoSegundos));

    // Chamado DENTRO da trava do book: so agenda (coalescido); o calculo roda fora dela, ao fim do intervalo minimo.
    private void Aquecer()
    {
        if (Interlocked.Exchange(ref _aquecimentoPendente, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (_retrato is { } r && r.Calculado + Intervalo - _relogio.GetUtcNow() is { Ticks: > 0 } espera)
                    await Task.Delay(espera).ConfigureAwait(false);
                Interlocked.Exchange(ref _aquecimentoPendente, 0);
                Recalcular(sobDemanda: false);
            }
            catch { Interlocked.Exchange(ref _aquecimentoPendente, 0); /* o proximo acesso tenta de novo */ }
        });
    }

    /// <summary>
    /// O retrato para uma LEITURA. Aquecido (producao): sempre o ultimo pronto, mesmo de um ciclo anterior (o
    /// pre-aquecimento ja esta refazendo em segundo plano; o aceite valida a versao de cada perna), entao request nao
    /// calcula. Sem aquecimento (testes): calcula na leitura, uma vez por ciclo.
    /// </summary>
    private Retrato RetratoAtual()
        => _aquecido && _retrato is { } pronto ? pronto : Recalcular(sobDemanda: true);

    /// <summary>
    /// Calcula uma vez por ciclo do book. Dentro do intervalo minimo desde o ultimo calculo, fica o retrato anterior.
    /// </summary>
    private Retrato Recalcular(bool sobDemanda)
    {
        if (Valido(_retrato) is { } r) return r;
        lock (_travaCalculo)
        {
            if (Valido(_retrato) is { } r2) return r2;
            var ciclo = _book.Ciclo;
            Interlocked.Increment(ref _recalculos);
            if (sobDemanda) Interlocked.Increment(ref _recalculosSobDemanda);
            var agora = _relogio.GetUtcNow();
            var jogos = _book.Listar().Where(j => PreJogoFutebol(j, agora)).ToList();
            var sugeridas = new Dictionary<FixtureId, OfertaTurbinada>();
            foreach (var j in jogos)
                if (Oferta(j, turbinada: false, null) is { } o) sugeridas[j.Jogo.Id] = o.Oferta;
            var novo = new Retrato(ciclo, agora, CalcularTurbinadas(jogos), sugeridas);
            _retrato = novo;
            return novo;
        }
    }

    private Retrato? Valido(Retrato? r)
        => r is not null && (r.Ciclo == _book.Ciclo || _relogio.GetUtcNow() - r.Calculado < Intervalo) ? r : null;

    public IReadOnlyList<OfertaTurbinada> Vigentes() => RetratoAtual().Turbinadas;

    private IReadOnlyList<OfertaTurbinada> CalcularTurbinadas(IReadOnlyList<JogoNoBook> preJogo)
    {
        if (_opcoes.FatorOddTurbinada <= 1m) return [];
        var jogos = preJogo
            .Select(j => (Jogo: j, Posicao: _opcoes.Posicao(Esportes.SportKey(j.Jogo))))
            .Where(x => x.Posicao is not null)
            .OrderBy(x => x.Posicao).ThenBy(x => x.Jogo.Jogo.Inicio).ThenBy(x => x.Jogo.Jogo.Id.Value, StringComparer.Ordinal)
            .Select(x => x.Jogo);

        var ofertas = new List<OfertaTurbinada>();
        var usados = new HashSet<string>();
        foreach (var jogo in jogos)
        {
            if (ofertas.Count >= _opcoes.MaxTurbinadas) break;
            if (Oferta(jogo, turbinada: true, usados) is not { } o) continue;
            ofertas.Add(o.Oferta);
            usados.Add(o.Arquetipo);
        }
        return ofertas;
    }

    public OfertaTurbinada? Sugerida(FixtureId jogo) => RetratoAtual().Sugeridas.GetValueOrDefault(jogo);

    /// <summary>
    /// Turbinada vigente pelo id (do retrato do ciclo; o aceite confere a versao de cada preco); null = nao vale mais. A sugerida nao passa por aqui: ela e um
    /// Criar aposta comum (mesmo preco), cotado de novo no aceite.
    /// </summary>
    public OfertaTurbinada? Vigente(string id)
        => id.StartsWith(PrefixoTurbinada, StringComparison.Ordinal) ? Vigentes().FirstOrDefault(o => o.Id == id) : null;

    private static bool PreJogoFutebol(JogoNoBook j, DateTimeOffset agora)
        => j.Jogo.Status == FixtureStatus.Scheduled && j.Jogo.Inicio > agora && Esportes.DoJogo(j.Jogo) == Esportes.Futebol;

    private sealed record Candidata(string Chave, MarketId Mercado, SelectionId Selecao, string Tipo, string Opcao, decimal Odd,
        long Versao, string Rotulo);

    private (OfertaTurbinada Oferta, string Arquetipo)? Oferta(JogoNoBook jogo, bool turbinada, IReadOnlySet<string>? usados)
    {
        if (_criarAposta.Calibracao(jogo) is not { } cal) return null;
        var matriz = ModeloGols.Matriz(cal.Modelo);
        var candidatas = Candidatas(jogo).ToDictionary(c => c.Chave);

        // Ordem fixa por jogo (hash do id); na vitrine, os arquetipos ainda nao usados primeiro.
        var inicio = (int)(Fnv(jogo.Jogo.Id.Value) % (uint)Arquetipos.Length);
        var ordem = Enumerable.Range(0, Arquetipos.Length).Select(k => Arquetipos[(inicio + k) % Arquetipos.Length])
            .OrderBy(a => usados?.Contains(a.Nome) == true ? 1 : 0)
            .ToList();

        foreach (var arq in ordem)
        {
            var variantes = Variantes(arq, candidatas)
                .Select(v => (Pernas: v, P: Prob(matriz, v)))
                .Where(v => v.P is > 1e-6 && !Redundante(matriz, v.Pernas, v.P!.Value))
                .OrderBy(v => v.P!.Value)
                .ThenBy(v => string.Join("|", v.Pernas.Select(c => c.Selecao.Value)), StringComparer.Ordinal);
            foreach (var (pernas, p) in variantes)
            {
                if (Precificar(jogo, cal.Modelo, pernas, p!.Value, turbinada, arq.Nome) is { } oferta)
                    return (oferta, arq.Nome);
            }
        }
        return null;
    }

    private OfertaTurbinada? Precificar(JogoNoBook jogo, ParametrosModeloGols modelo, IReadOnlyList<Candidata> pernas, double p,
        bool turbinada, string arquetipo)
    {
        // Referencia verdadeira: o preco que o Criar aposta cobra pelas MESMAS pernas (margem normal + fator global).
        if (_criarAposta.Cotar(pernas.Select(c => c.Selecao).ToList()).Cotacao is not { } diy) return null;
        var original = diy.Odd;
        if (original < _opcoes.OddMinimaCombo || original > _opcoes.OddMaximaCombo || original > _tetos.TetoOddCombinada) return null;

        var prob = (decimal)p;
        var final = original;
        var fator = 1m;
        if (turbinada)
        {
            fator = _opcoes.FatorOddTurbinada;
            var tetoGenerosidade = Piso2(1m / prob * (1m + Math.Max(0m, _opcoes.TetoGenerosidadeTurbinada)));
            final = Math.Min(Math.Min(Piso2(original * fator), tetoGenerosidade), _tetos.TetoOddCombinada);
            if (final <= original) return null; // sem espaco para um boost real
        }
        var hold = Math.Round(1m - prob * final, 4);
        var margem = Math.Round(1m / (prob * final) - 1m, 6);

        var pernasOferta = pernas.Select(c => new PernaTurbinada(jogo.Jogo.Id, c.Mercado, c.Selecao, c.Odd, c.Versao, c.Odd)).ToList();
        var tipo = turbinada ? "turbinada" : "sugerida";
        var chave = string.Join("|", pernasOferta.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Selecao.Value}@{x.Versao}:{x.OddOriginal}")))
            + string.Create(CultureInfo.InvariantCulture, $"|{tipo}|{original}>{final}");
        var id = (turbinada ? PrefixoTurbinada : PrefixoSugerida)
            + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chave)))[..16].ToLowerInvariant();

        return new OfertaTurbinada(id, $"{jogo.Jogo.Mandante} x {jogo.Jogo.Visitante}",
            string.Join(" + ", pernas.Select(c => c.Rotulo)), pernasOferta, original, final, fator,
            Piso2(_tetos.TetoRetornoPorBilhete / final), modelo, Math.Round(prob, 6), margem, hold);
    }

    /// <summary>Variantes do arquetipo: uma alternativa por slot obrigatorio, com ou sem cada opcional (2..4 pernas).</summary>
    private static IEnumerable<IReadOnlyList<Candidata>> Variantes(Arquetipo a, IReadOnlyDictionary<string, Candidata> c)
    {
        IEnumerable<List<Candidata>> Rec(int i)
        {
            var slots = a.Obrigatorias.Length + a.Opcionais.Length;
            if (i == slots) { yield return []; yield break; }
            var opcional = i >= a.Obrigatorias.Length;
            var alternativas = (opcional ? a.Opcionais[i - a.Obrigatorias.Length] : a.Obrigatorias[i])
                .Where(c.ContainsKey).Select(k => c[k]).ToList();
            foreach (var resto in Rec(i + 1))
            {
                if (opcional) yield return resto;
                foreach (var alt in alternativas) yield return [alt, .. resto];
            }
        }
        return Rec(0).Where(v => v.Count is >= 2 and <= 4); // slot obrigatorio sem alternativa: nenhuma variante
    }

    // Perna implicada pelas outras: nao acrescenta nada ao combo.
    private static bool Redundante(double[,] m, IReadOnlyList<Candidata> pernas, double p)
        => pernas.Any(c => Prob(m, pernas.Where(x => x != c).ToList()) is { } sem && sem - p < 0.005);

    private List<Candidata> Candidatas(JogoNoBook jogo)
    {
        var r = new List<Candidata>();
        if (Mercado(jogo, "1x2") is not { } m1x2) return r;
        var abertas1x2 = Abertas(m1x2, "").ToList();
        var casa = abertas1x2.FirstOrDefault(c => c.Opcao == "casa");
        var fora = abertas1x2.FirstOrDefault(c => c.Opcao == "fora");
        if (casa is null || fora is null) return r;
        var favCasa = casa.Odd <= fora.Odd;
        var fav = favCasa ? casa : fora;
        r.Add(fav with { Chave = "fav", Rotulo = $"{fav.Rotulo} vence" });

        // Handicap -1.5 do favorito (linha do mandante: -1.5 casa; +1.5 fora).
        var linhaHcp = favCasa ? -1.5m : 1.5m;
        if (jogo.Mercados.FirstOrDefault(x => x.Mercado.Tipo.StartsWith("handicap_", StringComparison.Ordinal)
                && Linha(x.Mercado.Tipo["handicap_".Length..]) == linhaHcp) is { } hcp
            && Abertas(hcp, "hcp").FirstOrDefault(c => c.Opcao == (favCasa ? "casa" : "fora")) is { } h)
            r.Add(h with { Rotulo = $"{fav.Rotulo} vence por 2+" });

        foreach (var (l, k) in new[] { ("2.5", "o25"), ("3.5", "o35") })
            if (Mercado(jogo, $"total_gols_{l}") is { } t && Abertas(t, k).FirstOrDefault(c => c.Opcao == "mais") is { } g)
                r.Add(g with { Rotulo = $"Mais de {l} gols" });

        if (Mercado(jogo, "ambas_marcam") is { } am && Abertas(am, "btts").FirstOrDefault(c => c.Opcao == "sim") is { } btts)
            r.Add(btts with { Rotulo = "Ambas marcam" });

        if (Mercado(jogo, $"total_{(favCasa ? "casa" : "fora")}_1.5") is { } tt && Abertas(tt, "favGols").FirstOrDefault(c => c.Opcao == "mais") is { } fg)
            r.Add(fg with { Rotulo = $"{fav.Rotulo} marca 2+" });
        return r;
    }

    private static MercadoNoBook? Mercado(JogoNoBook j, string tipo) => j.Mercados.FirstOrDefault(m => m.Mercado.Tipo == tipo);

    // Selecoes abertas do mercado, no preco OFERTADO (o que o cliente ve na lista), com a versao do preco.
    private IEnumerable<Candidata> Abertas(MercadoNoBook m, string chave)
    {
        if (!m.Aberto) yield break;
        foreach (var s in m.Selecoes)
        {
            if (_odds.Ofertar(s.Preco) is not { Estado: PriceState.Open } p || p.Odd <= 1m) continue;
            var id = s.Selecao.Id.Value;
            var opcao = id.StartsWith(m.Mercado.Id.Value + ":", StringComparison.Ordinal) ? id[(m.Mercado.Id.Value.Length + 1)..] : id;
            if (!ModeloGols.CobertaConjunta(m.Mercado.Tipo, opcao)) continue;
            yield return new Candidata(chave, m.Mercado.Id, s.Selecao.Id, m.Mercado.Tipo, opcao, p.Odd, p.Version, s.Selecao.Rotulo);
        }
    }

    private static double? Prob(double[,] m, IReadOnlyList<Candidata> pernas)
        => ModeloGols.ProbabilidadeConjuntaMercados(m, pernas.Select(p => (p.Tipo, p.Opcao)).ToList());

    /// <summary>FNV-1a 32 bits: o mesmo arquetipo inicial para o mesmo jogo em qualquer processo.</summary>
    private static uint Fnv(string texto)
    {
        var h = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(texto)) { h ^= b; h *= 16777619u; }
        return h;
    }

    private static decimal? Linha(string texto)
        => decimal.TryParse(texto, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var l) ? l : null;

    private static decimal Piso2(decimal x) => Math.Floor(x * 100m) / 100m;
}
