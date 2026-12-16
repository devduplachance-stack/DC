using System.Collections.Concurrent;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.Precificacao;

/// <summary>Criar Aposta (same-game, secao "CriarAposta").</summary>
public sealed class CriarApostaOpcoes
{
    public const string Secao = "CriarAposta";

    /// <summary>Margem SGM = margem do 1x2 do jogo + estes pontos (0.03 = +3 pontos).</summary>
    public decimal PontosMargem { get; set; } = 0.03m;

    /// <summary>Odd combinada (base, antes do fator global) abaixo disto: recusada.</summary>
    public decimal OddMinima { get; set; } = 1.10m;

    /// <summary>Maximo de pernas num Criar Aposta.</summary>
    public int MaxPernas { get; set; } = 8;
}

/// <summary>
/// Calibra o modelo de gols (Poisson + Dixon-Coles) para REPRODUZIR as probabilidades justas que o pipeline ja
/// produz: 1x2 (casa/empate/fora) + Over/Under de gols (2.5 principal; outras linhas .5 refinam com peso menor).
/// Minimos quadrados por Nelder-Mead em (ln lambda_casa, ln lambda_fora, rho). 3 parametros e 3 alvos
/// independentes (casa, fora, over 2.5): em geral o ajuste e exato.
/// </summary>
public static class CalibracaoModeloGols
{
    public const double RhoMaximo = 0.35;

    public sealed record LinhaTotal(double Linha, double PMais, double Peso = 1.0);

    public static ParametrosModeloGols Calibrar(double pCasa, double pEmpate, double pFora, IReadOnlyList<LinhaTotal> totais)
    {
        // Chute inicial: total de gols pelo over da linha principal, dividido pelo favoritismo.
        var principal = totais.OrderByDescending(t => t.Peso).ThenBy(t => Math.Abs(t.Linha - 2.5)).FirstOrDefault();
        var total = principal is null ? 2.6 : Math.Clamp(2.6 + (principal.PMais - 0.5) * 2.5, 1.2, 4.5);
        var lc0 = total / 2 * (1 + (pCasa - pFora));
        var lf0 = Math.Max(0.15, total - lc0);

        double Erro(double[] x)
        {
            var p = Parametros(x);
            var m = ModeloGols.Matriz(p);
            var (c, e, f) = ModeloGols.Resultado(m);
            var erro = Sq(c - pCasa) + Sq(e - pEmpate) + Sq(f - pFora);
            foreach (var t in totais) erro += t.Peso * Sq(ModeloGols.Mais(m, t.Linha) - t.PMais);
            return erro;
        }

        var x = NelderMead(Erro, [Math.Log(Math.Max(0.15, lc0)), Math.Log(lf0), 0.0]);
        x = NelderMead(Erro, x); // reinicio do melhor ponto: escapa de simplex degenerado
        return Parametros(x);
    }

    private static ParametrosModeloGols Parametros(double[] x)
    {
        double lc = Math.Exp(Math.Clamp(x[0], -3, 2.2)), lf = Math.Exp(Math.Clamp(x[1], -3, 2.2));
        var (min, max) = ModeloGols.FaixaRho(lc, lf);
        var rho = Math.Clamp(x[2], Math.Max(min, -RhoMaximo), Math.Min(max, RhoMaximo));
        return new ParametrosModeloGols(lc, lf, rho);
    }

    private static double Sq(double v) => v * v;

    /// <summary>Nelder-Mead classico (reflexao 1, expansao 2, contracao 0,5, encolhimento 0,5).</summary>
    private static double[] NelderMead(Func<double[], double> f, double[] inicio, int maxIter = 4000, double tol = 1e-15)
    {
        var n = inicio.Length;
        var s = new double[n + 1][];
        s[0] = (double[])inicio.Clone();
        for (var i = 0; i < n; i++)
        {
            s[i + 1] = (double[])inicio.Clone();
            s[i + 1][i] += i == n - 1 ? 0.05 : 0.15;
        }
        var v = s.Select(f).ToArray();

        for (var it = 0; it < maxIter; it++)
        {
            var ordem = Enumerable.Range(0, n + 1).OrderBy(i => v[i]).ToArray();
            s = ordem.Select(i => s[i]).ToArray();
            v = ordem.Select(i => v[i]).ToArray();
            if (v[n] - v[0] < tol) break;

            var c = new double[n];
            for (var i = 0; i < n; i++)
                for (var k = 0; k < n; k++) c[k] += s[i][k] / n;
            double[] Ponto(double a) => c.Select((ck, k) => ck + a * (s[n][k] - ck)).ToArray();

            var r = Ponto(-1); var fr = f(r);
            if (fr < v[0])
            {
                var e = Ponto(-2); var fe = f(e);
                (s[n], v[n]) = fe < fr ? (e, fe) : (r, fr);
            }
            else if (fr < v[n - 1])
            {
                (s[n], v[n]) = (r, fr);
            }
            else
            {
                var k2 = fr < v[n] ? Ponto(-0.5) : Ponto(0.5);
                var fk = f(k2);
                if (fk < Math.Min(fr, v[n]))
                    (s[n], v[n]) = (k2, fk);
                else
                    for (var i = 1; i <= n; i++)
                    {
                        s[i] = s[i].Select((xi, k) => s[0][k] + 0.5 * (xi - s[0][k])).ToArray();
                        v[i] = f(s[i]);
                    }
            }
        }
        return s[Array.IndexOf(v, v.Min())];
    }
}

/// <summary>
/// Criar Aposta (bet builder same-game, futebol, pre-jogo). Valida as pernas server-side e cota pela probabilidade
/// CONJUNTA do modelo de gols (soma de P(i,j) nos placares em que todas ganham), NUNCA multiplicando odds.
/// <list type="bullet">
/// <item>Escopo: todo mercado que o modelo decide pelo placar final (ModeloGols.CobertaConjunta): 1x2, dupla chance,
/// empate anula, totais do jogo e por time, ambas marcam, handicap (asiatico inteiro/.5 e europeu), placar exato
/// ("{jogo}:placar_exato:{i}-{j}" ou "outro", precificado pelo modelo), par/impar, gols exatos, faixa, margem de vitoria,
/// quais times marcam, sem sofrer gol. Escanteio, cartao, prop, tempo, 1o/ultimo a marcar: recusados (seguem como simples).</item>
/// <item>Todas do MESMO jogo, de futebol, que nao comecou; mercado aberto e preco aberto; um mercado por perna; 2..MaxPernas.</item>
/// <item>Modelo: calibrado nas probabilidades justas do pipeline, lidas do book pelo de-vig (odd do book = 1/(p(1+m)):
/// normalizar 1/odd devolve p). A margem do 1x2 e o overround do proprio 1x2 do jogo.</item>
/// <item>Odd = 1 / (P x (1 + margem_1x2 + PontosMargem)), truncada; abaixo de OddMinima, recusa. Depois o fator global.</item>
/// </list>
/// </summary>
public sealed class CriarApostaService : ICriarApostaPort
{
    public const string TipoPlacarExato = "placar_exato";

    private readonly PriceBook _book;
    private readonly IAjusteOddsPort _ajuste;
    private readonly CriarApostaOpcoes _opcoes;
    private readonly TimeProvider _relogio;
    private readonly ConcurrentDictionary<(FixtureId, string), ParametrosModeloGols> _calibrados = new();

    public CriarApostaService(PriceBook book, IAjusteOddsPort ajuste, IOptions<CriarApostaOpcoes> opcoes, TimeProvider relogio)
    {
        _book = book;
        _ajuste = ajuste;
        _opcoes = opcoes.Value;
        _relogio = relogio;
    }

    public ResultadoCriarAposta Cotar(IReadOnlyList<SelectionId> pernas)
    {
        if (pernas.Count < 2) return Recusa("Criar Aposta precisa de pelo menos duas seleções do mesmo jogo");
        if (pernas.Count > Math.Max(2, _opcoes.MaxPernas)) return Recusa($"Criar Aposta aceita no máximo {_opcoes.MaxPernas} seleções");
        if (pernas.Distinct().Count() != pernas.Count) return Recusa("seleção repetida no Criar Aposta");

        // Jogo de cada perna: o do catalogo da casa (book), ou o prefixo do placar exato sintetico.
        var jogos = new List<FixtureId>(pernas.Count);
        foreach (var p in pernas)
        {
            if (PlacarExatoSintetico(p) is { } pe) { jogos.Add(pe.Jogo); continue; }
            if (_book.ObterVinculo(p) is not { } v) return Recusa("seleção indisponível");
            jogos.Add(v.FixtureId);
        }
        if (jogos.Distinct().Count() != 1) return Recusa("Criar Aposta combina seleções de UM jogo só");
        var jogoId = jogos[0];
        if (_book.ObterJogo(jogoId) is not { } jogo) return Recusa("jogo indisponível");
        if (Esportes.DoJogo(jogo.Jogo) != Esportes.Futebol) return Recusa("Criar Aposta: por enquanto só futebol");
        if (jogo.Jogo.Status != FixtureStatus.Scheduled || jogo.Jogo.Inicio <= _relogio.GetUtcNow())
            return Recusa("Criar Aposta: só pré-jogo por enquanto (o jogo já começou)");

        // Pernas: mercado coberto, aberto, com preco aberto; um mercado por perna.
        var lidas = new List<(SelectionId Sel, MarketId Mercado, string Tipo, string Opcao, Market? M, SelecaoNoBook? S)>();
        foreach (var p in pernas)
        {
            if (PlacarExatoSintetico(p) is { } pe)
            {
                if (!ModeloGols.CobertaConjunta(TipoPlacarExato, pe.Opcao)) return Recusa("placar exato inválido");
                lidas.Add((p, new MarketId($"{jogoId.Value}:{TipoPlacarExato}"), TipoPlacarExato, pe.Opcao, null, null));
                continue;
            }
            var mercado = jogo.Mercados.FirstOrDefault(m => m.Selecoes.Any(s => s.Selecao.Id == p));
            if (mercado is null) return Recusa("seleção indisponível");
            var tipo = mercado.Mercado.Tipo;
            var opcao = p.Value.StartsWith(mercado.Mercado.Id.Value + ":", StringComparison.Ordinal)
                ? p.Value[(mercado.Mercado.Id.Value.Length + 1)..] : p.Value;
            if (!ModeloGols.CobertaConjunta(tipo, opcao))
                return Recusa($"{mercado.Mercado.Nome} não entra no Criar Aposta (escanteios, cartões, jogadores e tempos ficam de fora; aposte como simples)");
            var sel = mercado.Selecoes.First(s => s.Selecao.Id == p);
            if (!mercado.Aberto || sel.Preco is not { Estado: PriceState.Open } pr || pr.Odd <= 1m) return Recusa("mercado fechado");
            lidas.Add((p, mercado.Mercado.Id, tipo, opcao, mercado.Mercado, sel));
        }
        if (lidas.GroupBy(l => l.Mercado).Any(g => g.Count() > 1)) return Recusa("Criar Aposta aceita uma seleção por mercado");

        // Modelo calibrado nas probabilidades justas do jogo.
        if (Calibracao(jogo) is not { } cal) return Recusa("Criar Aposta indisponível para este jogo (sem resultado e total de gols para o modelo)");
        var matriz = ModeloGols.Matriz(cal.Modelo);
        var prob = ModeloGols.ProbabilidadeConjuntaMercados(matriz, lidas.Select(l => (l.Tipo, l.Opcao)).ToList());
        if (prob is not > 1e-9) return Recusa("pernas incompatíveis: não há placar em que todas ganhem");

        // 6 casas: a mesma precisao da coluna (numeric(9,6)), para a re-precificacao na liquidacao usar a margem exata do aceite.
        var margem = Math.Round(cal.Margem1x2 + _opcoes.PontosMargem, 6);
        var oddBase = ModeloGols.OddComMargem(prob.Value, margem);
        if (oddBase < _opcoes.OddMinima) return Recusa($"odd combinada abaixo da mínima ({_opcoes.OddMinima:0.00})");
        var odd = _ajuste.Ajustar(oddBase);

        var v0 = _book.ObterVinculo(lidas.First(l => l.S is not null).Sel);
        var pernasCotadas = lidas.Select(l =>
        {
            if (l.S is null) // placar exato: odd de referencia do proprio modelo
            {
                var pPlacar = ModeloGols.ProbabilidadeMercado(matriz, TipoPlacarExato, l.Opcao) ?? 0;
                var rotulo = ModeloGols.PlacarExato(l.Opcao) is var (c, f)
                    ? $"{jogo.Jogo.Mandante} {c} x {f} {jogo.Jogo.Visitante}" : "Outro placar";
                return new PernaCriarAposta(l.Sel, l.Mercado, _ajuste.Ajustar(ModeloGols.OddComMargem(pPlacar, margem)),
                    "Placar exato", rotulo, null);
            }
            return new PernaCriarAposta(l.Sel, l.Mercado, _ajuste.Ajustar(l.S.Preco!.Odd), l.M!.Nome, l.S.Selecao.Rotulo, Linha(l.Tipo));
        }).ToList();

        return new ResultadoCriarAposta(new CotacaoCriarAposta(
            jogoId, odd, oddBase, Math.Round((decimal)prob.Value, 6), margem, cal.Modelo, pernasCotadas,
            jogo.Jogo.Mandante, jogo.Jogo.Visitante, v0?.Competicao ?? jogo.Jogo.Liga, jogo.Jogo.Inicio), null);
    }

    /// <summary>
    /// De-vig do 1x2 e das linhas .5 de total de gols do book (odds BASE, sem o fator) -> calibracao (cache por
    /// jogo + precos). Margem do 1x2 = overround do proprio 1x2. Null sem 1x2 aberto ou sem linha de total.
    /// </summary>
    public (ParametrosModeloGols Modelo, decimal Margem1x2)? Calibracao(JogoNoBook jogo)
    {
        var m1x2 = jogo.Mercados.FirstOrDefault(m => m.Mercado.Tipo == "1x2" && m.Aberto);
        var o = m1x2 is null ? null : new[] { "casa", "empate", "fora" }
            .Select(op => m1x2.Selecoes.FirstOrDefault(s => s.Selecao.Id.Value == $"{m1x2.Mercado.Id.Value}:{op}")?.Preco)
            .ToArray();
        if (o is null || o.Any(p => p is not { Estado: PriceState.Open } || p.Odd <= 1m)) return null;
        var inv = o.Select(p => 1m / p!.Odd).ToArray();
        var soma = inv.Sum();
        var margem1x2 = Math.Max(0m, soma - 1m);
        // Probabilidade justa: a que veio com o preco (a odd ja tem margem com inclinacao favorito-azarao, que o
        // de-vig proporcional nao desfaz); sem ela (fonte que repassa odd), o de-vig proporcional do proprio 1x2.
        var justas = o.All(p => p!.ProbabilidadeJusta is > 0m)
            ? o.Select(p => p!.ProbabilidadeJusta!.Value).ToArray()
            : inv.Select(x => x / soma).ToArray();
        var somaJustas = justas.Sum();

        var linhas = new List<CalibracaoModeloGols.LinhaTotal>();
        foreach (var m in jogo.Mercados.Where(m => m.Aberto && m.Mercado.Tipo.StartsWith("total_gols_", StringComparison.Ordinal)))
        {
            if (Linha(m.Mercado.Tipo) is not { } l || l * 2 % 2 != 1) continue; // so .5 (sem push nem quarto)
            var mais = m.Selecoes.FirstOrDefault(s => s.Selecao.Id.Value.EndsWith(":mais", StringComparison.Ordinal))?.Preco;
            var menos = m.Selecoes.FirstOrDefault(s => s.Selecao.Id.Value.EndsWith(":menos", StringComparison.Ordinal))?.Preco;
            if (mais is not { Estado: PriceState.Open } || menos is not { Estado: PriceState.Open } || mais.Odd <= 1m || menos.Odd <= 1m) continue;
            var pMais = mais.ProbabilidadeJusta is > 0m && menos.ProbabilidadeJusta is > 0m
                ? mais.ProbabilidadeJusta.Value / (mais.ProbabilidadeJusta.Value + menos.ProbabilidadeJusta.Value)
                : (1m / mais.Odd) / (1m / mais.Odd + 1m / menos.Odd);
            linhas.Add(new((double)l, (double)pMais, l == 2.5m ? 1.0 : 0.5));
        }
        if (linhas.Count == 0) return null;

        var chave = string.Join("|", justas.Concat(linhas.SelectMany(x => new[] { (decimal)x.Linha, (decimal)x.PMais })));
        var modelo = _calibrados.GetOrAdd((jogo.Jogo.Id, chave), _ => CalibracaoModeloGols.Calibrar(
            (double)(justas[0] / somaJustas), (double)(justas[1] / somaJustas), (double)(justas[2] / somaJustas), linhas));
        if (_calibrados.Count > 5000) _calibrados.Clear(); // jogos antigos: recalibra quando pedir de novo
        return (modelo, margem1x2);
    }

    private static decimal? Linha(string tipo)
    {
        var i = tipo.LastIndexOf('_');
        return i >= 0 && decimal.TryParse(tipo[(i + 1)..], System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture, out var l) && (tipo.StartsWith("total_gols_") || tipo.StartsWith("handicap_")) ? l : null;
    }

    /// <summary>"{jogo}:placar_exato:{i}-{j}" -> (jogo, "i-j"); outra coisa -> null.</summary>
    public static (FixtureId Jogo, string Opcao)? PlacarExatoSintetico(SelectionId s)
    {
        var marca = $":{TipoPlacarExato}:";
        var i = s.Value.IndexOf(marca, StringComparison.Ordinal);
        return i > 0 ? (new FixtureId(s.Value[..i]), s.Value[(i + marca.Length)..]) : null;
    }

    private static ResultadoCriarAposta Recusa(string motivo) => new(null, motivo);
}
