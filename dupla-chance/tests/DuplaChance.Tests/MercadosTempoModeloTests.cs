using System.Text.Json;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.OddsApiIo;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Orquestrador;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;
using PlacarFinal = DuplaChance.Orquestrador.PlacarFinal;

namespace DuplaChance.Tests;

// Mercados de tempo e combinados pelo modelo: divisao 1o/2o tempo calibrada na linha de total do 1o tempo do feed,
// margem do tier Tempo e liquidacao pelo placar de cada periodo batendo com o preco.
public sealed class MercadosTempoModeloTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private const string Recente = "2026-12-15T11:55:00Z";
    private static readonly LigaResolvida Epl = new("england-premier-league", "soccer_epl", "Premier League", "Inglaterra", "premier-league");
    private static readonly ParametrosModeloGols Jogo = new(1.55, 1.15, -0.08);

    // 1x2 e Totals 2.5 sharp (Betfair liquido); Totals HT so na Bet365 (varejo) quando pedido.
    private static string Evento(bool comTotalHt, string overHt = "1.40", string underHt = "2.90") => $$"""
    {
      "id": 77, "home": "Arsenal", "away": "Chelsea", "date": "2026-12-16T20:00:00Z", "status": "pending",
      "league": {"name": "England - Premier League", "slug": "england-premier-league"},
      "bookmakers": {
        "Bet365": [
          {"name": "ML", "updatedAt": "{{Recente}}", "odds": [{"home": "2.10", "draw": "3.40", "away": "3.50"}]},
          {"name": "Totals", "updatedAt": "{{Recente}}", "odds": [{"hdp": 2.5, "over": "1.95", "under": "1.85"}]}
          {{(comTotalHt ? $$""", {"name": "Totals HT", "updatedAt": "{{Recente}}", "odds": [{"hdp": 0.5, "over": "{{overHt}}", "under": "{{underHt}}"}]}""" : "")}}
        ],
        "Betfair Exchange": [
          {"name": "ML", "updatedAt": "{{Recente}}", "odds": [
            {"orderBook": {"marketMatched": 184000}, "home": "2.20", "layHome": "2.22", "draw": "3.55", "layDraw": "3.60", "away": "3.70", "layAway": "3.75"}]},
          {"name": "Totals", "updatedAt": "{{Recente}}", "odds": [
            {"orderBook": {"marketMatched": 31000}, "hdp": 2.5, "over": "2.02", "layOver": "2.04", "under": "1.96", "layUnder": "1.98"}]}
        ]
      }
    }
    """;

    private static readonly Precificador Precificador = new(Options.Create(new PrecificacaoOpcoes()));

    private static LoteOddsApiIo Montar(string json, Action<OddsApiIoOpcoes>? ajuste = null)
    {
        var o = new OddsApiIoOpcoes { ApiKey = "x" };
        ajuste?.Invoke(o);
        var ctx = new ContextoMapeamento(Agora, o, o.Referencia.Niveis(), new HashSet<string>(), Precificador);
        var e = JsonSerializer.Deserialize<OiEventoOdds>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        return OddsApiIoMapeador.MontarLote([(e, Epl)], ctx);
    }

    private static decimal Justa(LoteOddsApiIo r, string tipo, string opcao)
        => r.Lote.Precos.Single(p => p.SelectionId.Value == $"oi-77:{tipo}:{opcao}").ProbabilidadeJusta!.Value;

    private static List<string> Opcoes(LoteOddsApiIo r, Market m)
        => r.Lote.Selecoes.Where(s => s.MarketId == m.Id).Select(s => s.Id.Value[(m.Id.Value.Length + 1)..]).ToList();

    // ---------- divisao 1o/2o tempo ----------

    [Theory]
    [InlineData(0.38)]
    [InlineData(0.45)]
    [InlineData(0.52)]
    public void Fracao_do_1o_tempo_e_recuperada_das_linhas_de_total_do_1o_tempo(double fracao)
    {
        var ht = ModeloGols.Matriz(new ParametrosModeloTempos(Jogo, fracao).PrimeiroTempo);
        var linhas = new[] { 0.5, 1.5 }.Select(l => new ModeloTempos.LinhaTotalTempo(l, ModeloGols.Mais(ht, l))).ToList();

        var (f, calibrou) = ModeloTempos.CalibrarFracao(Jogo, linhas);

        calibrou.Should().BeTrue();
        f.Should().BeApproximately(fracao, 0.0005);
    }

    [Fact]
    public void Sem_linha_do_1o_tempo_usa_a_fracao_padrao()
    {
        ModeloTempos.CalibrarFracao(Jogo, []).Should().Be((ModeloTempos.FracaoPadrao, false));
        OddsApiIoMapeador.ModeloTemposDoJogo(Jogo, [], 0.42).FracaoPrimeiroTempo.Should().Be(0.42);
        OddsApiIoMapeador.ModeloTemposDoJogo(Jogo, [], 0.9).FracaoPrimeiroTempo.Should().Be(ModeloTempos.FracaoMaxima, "fora da faixa: limitada");
    }

    [Fact]
    public void Divisao_conserva_os_gols_do_jogo()
    {
        var t = new ParametrosModeloTempos(Jogo, 0.44);
        (t.PrimeiroTempo.LambdaCasa + t.SegundoTempo.LambdaCasa).Should().BeApproximately(Jogo.LambdaCasa, 1e-12);
        (t.PrimeiroTempo.LambdaFora + t.SegundoTempo.LambdaFora).Should().BeApproximately(Jogo.LambdaFora, 1e-12);
        t.PrimeiroTempo.Rho.Should().Be(Jogo.Rho);
    }

    [Fact]
    public void Com_a_linha_HT_no_feed_o_total_do_1o_tempo_bate_com_ela_e_sem_ela_sai_do_padrao()
    {
        var com = Montar(Evento(comTotalHt: true));
        var htMais = Devig.DeOdds([1.40m, 2.90m], new PrecificacaoOpcoes().MetodoDevig)[0];
        Justa(com, "primeiro_tempo_total_0.5", "mais").Should().BeApproximately(htMais, 0.002m, "calibrado na linha do feed");

        // Linha HT mais alta no feed -> mais gols no 1o tempo -> mais "Mais de 1.5 no 1o tempo" e menos no 2o.
        var alta = Montar(Evento(comTotalHt: true, overHt: "1.25", underHt: "3.90"));
        Justa(alta, "primeiro_tempo_total_1.5", "mais").Should().BeGreaterThan(Justa(com, "primeiro_tempo_total_1.5", "mais"));
        Justa(alta, "segundo_tempo_total_1.5", "mais").Should().BeLessThan(Justa(com, "segundo_tempo_total_1.5", "mais"));

        // Sem a linha HT: a fracao configurada (padrao 45%).
        var sem = Montar(Evento(comTotalHt: false), o => o.FracaoGolsPrimeiroTempo = 0.45);
        var outra = Montar(Evento(comTotalHt: false), o => o.FracaoGolsPrimeiroTempo = 0.40);
        Justa(outra, "primeiro_tempo_total_0.5", "mais").Should().BeLessThan(Justa(sem, "primeiro_tempo_total_0.5", "mais"));
    }

    // ---------- publicacao e margem ----------

    private static readonly string[] TiposEsperados =
    [
        "primeiro_tempo_total_0.5", "primeiro_tempo_total_1.5", "primeiro_tempo_total_2.5", "primeiro_tempo_1x2",
        "primeiro_tempo_dupla_chance", "primeiro_tempo_ambas_marcam", "primeiro_tempo_total_casa_0.5", "primeiro_tempo_total_fora_1.5",
        "primeiro_tempo_par_impar", "primeiro_tempo_primeiro_marcar",
        "segundo_tempo_total_0.5", "segundo_tempo_total_2.5", "segundo_tempo_1x2", "segundo_tempo_par_impar",
        "tempos_gol_em_ambos", "tempos_casa_marca_ambos", "tempos_fora_marca_ambos", "tempos_menos_1.5_ambos", "tempos_mais_gols",
        "resultado_total_1.5", "resultado_total_2.5", "resultado_total_3.5",
    ];

    [Fact]
    public void Publica_os_mercados_de_tempo_e_combinados_com_a_margem_do_tier_certo()
    {
        var r = Montar(Evento(comTotalHt: true));
        r.Lote.Mercados.Select(m => m.Tipo).Should().Contain(TiposEsperados);
        r.Lote.Mercados.Select(m => m.Tipo).Should().OnlyHaveUniqueItems();

        foreach (var tipo in TiposEsperados)
        {
            var a = r.Ancoras.Single(x => x.Tipo == tipo);
            var familia = tipo.StartsWith("resultado_total_", StringComparison.Ordinal) ? FamiliaMercado.GolsDerivados : FamiliaMercado.Tempo;
            a.Familia.Should().Be(familia, tipo);
            a.DoModelo.Should().BeTrue(tipo);
            a.Tier.Should().Be(TierAncora.Sharp, $"{tipo}: herda o tier do 1x2");
            a.Margem.Should().Be(Precificador.Margem(familia, TierAncora.Sharp), tipo);
        }
        Precificador.Margem(FamiliaMercado.Tempo, TierAncora.Sharp).Should().Be(0.10m, "tier tempo/secundario da escada");

        // Cada mercado soma 1 (exceto o 1o a marcar, ja casa+nenhum+fora = 1, e a dupla chance, soma 2).
        foreach (var m in r.Lote.Mercados.Where(m => TiposEsperados.Contains(m.Tipo)))
        {
            var soma = Opcoes(r, m).Sum(op => Justa(r, m.Tipo, op));
            soma.Should().BeApproximately(m.Tipo.EndsWith("dupla_chance", StringComparison.Ordinal) ? 2m : 1m, 0.00002m, m.Tipo);
        }

        // Odd ofertada = prob. justa com a margem da familia (sem ajuste de lado: odd < 1 / justa).
        var preco = r.Lote.Precos.Single(p => p.SelectionId.Value == "oi-77:tempos_mais_gols:segundo");
        preco.Odd.Should().BeLessThan(1m / preco.ProbabilidadeJusta!.Value);
    }

    [Fact]
    public void Combinado_1x2_mais_total_vem_da_distribuicao_conjunta()
    {
        var r = Montar(Evento(comTotalHt: true));
        // Casa & Mais + Casa & Menos = Casa; o mesmo para empate/fora; Mais total = soma dos tres "mais".
        var x = new[] { "casa", "empate", "fora" }.Select(res => Justa(r, "resultado_total_2.5", $"{res}_mais") + Justa(r, "resultado_total_2.5", $"{res}_menos")).ToList();
        x.Sum().Should().BeApproximately(1m, 0.00002m);
        x[0].Should().BeApproximately(Justa(r, "1x2", "casa"), 0.004m, "modelo calibrado no 1x2");
        var mais = Justa(r, "resultado_total_2.5", "casa_mais") + Justa(r, "resultado_total_2.5", "empate_mais") + Justa(r, "resultado_total_2.5", "fora_mais");
        mais.Should().BeApproximately(Justa(r, "total_gols_2.5", "mais"), 0.01m);
        // Correlacao: nao e o produto (empate com mais de 2.5 e bem menos provavel que P(empate) x P(mais)).
        Justa(r, "resultado_total_2.5", "empate_mais").Should().BeLessThan(Justa(r, "1x2", "empate") * mais * 0.8m);
    }

    [Fact]
    public void Feed_sharp_do_1o_tempo_vence_o_modelo_e_varejo_cai_para_o_modelo()
    {
        var r = Montar(Evento(comTotalHt: true));
        // So a Bet365 cota o Totals HT (uma casa = varejo): o mercado publicado e do modelo (calibrado nela).
        r.Ancoras.Single(a => a.Tipo == "primeiro_tempo_total_0.5").DoModelo.Should().BeTrue();
    }

    // ---------- liquidacao por periodo bate com o preco ----------

    /// <summary>
    /// Para cada mercado de tempo do lote: soma, sobre a distribuicao do modelo (1o x 2o tempo), o resultado da
    /// LIQUIDACAO (AvaliadorMercado do Orquestrador com intervalo + final) e confere com a prob. justa publicada.
    /// </summary>
    [Fact]
    public void Liquidacao_por_periodo_bate_com_o_preco_em_todos_os_mercados_de_tempo_e_combinados()
    {
        var r = Montar(Evento(comTotalHt: true));
        var modelo = OddsApiIoMapeador.ModeloDoJogo(new FixtureId("oi-77"), CalibracaoRef(r), Totais(r))!;
        var tempos = OddsApiIoMapeador.ModeloTemposDoJogo(modelo, TotaisHt(r));
        var mt = ModeloTempos.Matrizes(tempos);
        const int max = 8;
        var av = AvaliadorMercado.Padrao;

        var mercados = r.Lote.Mercados.Where(m => TiposEsperados.Contains(m.Tipo) && m.Tipo != ModeloTempos.TipoPrimeiroMarcarPrimeiroTempo).ToList();
        mercados.Should().HaveCount(TiposEsperados.Length - 1);
        foreach (var m in mercados)
            foreach (var op in Opcoes(r, m))
            {
                double ganha = 0, devolve = 0;
                for (var i = 0; i <= max; i++)
                    for (var j = 0; j <= max; j++)
                        for (var k = 0; k <= max; k++)
                            for (var l = 0; l <= max; l++)
                            {
                                var p = mt.PrimeiroTempo[i, j] * mt.SegundoTempo[k, l];
                                if (p < 1e-13) continue;
                                var (res, fora) = av.Avaliar(m.Tipo, op, new PlacarFinal(i + k, j + l, IntervaloCasa: i, IntervaloFora: j));
                                fora.Should().BeFalse($"{m.Tipo}:{op} em {i}-{j} / {i + k}-{j + l}");
                                if (res == ResultadoSelecao.Ganha) ganha += p;
                                else if (res == ResultadoSelecao.Devolvida) devolve += p;
                            }
                var esperado = m.Tipo.StartsWith("resultado_total_", StringComparison.Ordinal)
                    ? ModeloGols.ProbabilidadeMercado(ModeloGols.Matriz(modelo), m.Tipo, op)!.Value // so o placar final: matriz do jogo
                    : ganha / (1 - devolve);
                ((double)Justa(r, m.Tipo, op)).Should().BeApproximately(esperado, 0.0005, $"{m.Tipo}:{op}");
                if (!m.Tipo.StartsWith("resultado_total_", StringComparison.Ordinal))
                    ((double)Justa(r, m.Tipo, op)).Should().BeApproximately(ganha / (1 - devolve), 0.0005, $"{m.Tipo}:{op}");
            }
    }

    [Fact]
    public void Combinado_liquida_pelo_placar_final_igual_ao_preco_na_matriz_do_jogo()
    {
        var m = ModeloGols.Matriz(Jogo);
        foreach (var op in ModeloGols.OpcoesResultadoTotal)
        {
            double ganha = 0;
            for (var c = 0; c <= ModeloGols.MaxGols; c++)
                for (var f = 0; f <= ModeloGols.MaxGols; f++)
                    if (AvaliadorMercado.Padrao.Avaliar("resultado_total_2.5", op, new PlacarFinal(c, f)).Resultado == ResultadoSelecao.Ganha)
                        ganha += m[c, f];
            ModeloGols.ProbabilidadeMercado(m, "resultado_total_2.5", op)!.Value.Should().BeApproximately(ganha, 1e-12, op);
        }
    }

    [Fact]
    public void Primeiro_gol_do_1o_tempo_liquida_quando_o_placar_decide_e_bate_com_o_preco()
    {
        var mt = ModeloTempos.Matrizes(new ParametrosModeloTempos(Jogo, 0.44));
        double P(string op) => ModeloTempos.Probabilidade(mt, ModeloTempos.TipoPrimeiroMarcarPrimeiroTempo, op)!.Value;
        (P("casa") + P("nenhum") + P("fora")).Should().BeApproximately(1, 1e-9);

        double nenhum = 0, soCasa = 0, soFora = 0, indefinido = 0;
        for (var i = 0; i <= ModeloGols.MaxGols; i++)
            for (var j = 0; j <= ModeloGols.MaxGols; j++)
            {
                var (res, fora) = AvaliadorMercado.Padrao.Avaliar(ModeloTempos.TipoPrimeiroMarcarPrimeiroTempo, "casa",
                    new PlacarFinal(i + 1, j + 1, IntervaloCasa: i, IntervaloFora: j));
                var p = mt.PrimeiroTempo[i, j];
                if (fora) { indefinido += p; (i > 0 && j > 0).Should().BeTrue(); continue; }
                if (i == 0 && j == 0) nenhum += p; else if (res == ResultadoSelecao.Ganha) soCasa += p; else soFora += p;
            }
        nenhum.Should().BeApproximately(P("nenhum"), 1e-9, "0-0 no intervalo = nenhum");
        // O que o placar decide nunca passa do preco; o resto (os dois marcaram no 1o tempo) vai para a ordem dos gols.
        soCasa.Should().BeLessThanOrEqualTo(P("casa"));
        soFora.Should().BeLessThanOrEqualTo(P("fora"));
        (soCasa + soFora + nenhum + indefinido).Should().BeApproximately(1, 1e-9);
    }

    // ---------- casos de liquidacao (intervalo + final) ----------

    [Theory]
    // tipo, opcao, intervalo, final, resultado esperado
    [InlineData("primeiro_tempo_1x2", "casa", "1-0", "1-2", "Ganha")]
    [InlineData("segundo_tempo_1x2", "fora", "1-0", "1-2", "Ganha")]
    [InlineData("segundo_tempo_1x2", "empate", "1-0", "2-1", "Ganha")]
    [InlineData("primeiro_tempo_dupla_chance", "x2", "0-0", "3-0", "Ganha")]
    [InlineData("primeiro_tempo_total_0.5", "mais", "0-0", "4-0", "Perdida")]
    [InlineData("segundo_tempo_total_1.5", "mais", "0-0", "1-1", "Ganha")]
    [InlineData("primeiro_tempo_ambas_marcam", "sim", "1-1", "1-1", "Ganha")]
    [InlineData("primeiro_tempo_total_casa_0.5", "mais", "0-1", "3-1", "Perdida")]
    [InlineData("primeiro_tempo_par_impar", "impar", "2-1", "2-1", "Ganha")]
    [InlineData("segundo_tempo_par_impar", "par", "2-1", "2-1", "Ganha")]
    [InlineData("tempos_gol_em_ambos", "sim", "1-0", "1-0", "Perdida")]
    [InlineData("tempos_casa_marca_ambos", "sim", "1-0", "2-3", "Ganha")]
    [InlineData("tempos_fora_marca_ambos", "nao", "1-0", "2-3", "Ganha")]
    [InlineData("tempos_menos_1.5_ambos", "sim", "1-0", "1-1", "Ganha")]
    [InlineData("tempos_menos_1.5_ambos", "sim", "2-0", "2-0", "Perdida")]
    [InlineData("tempos_mais_gols", "segundo", "1-0", "2-2", "Ganha")]
    [InlineData("tempos_mais_gols", "igual", "1-0", "1-1", "Ganha")]
    [InlineData("primeiro_tempo_primeiro_marcar", "nenhum", "0-0", "2-2", "Ganha")]
    [InlineData("primeiro_tempo_primeiro_marcar", "fora", "0-2", "1-2", "Ganha")]
    [InlineData("intervalo_final", "empate-casa", "0-0", "1-0", "Ganha")]
    [InlineData("primeiro_marcar", "casa", "1-0", "1-2", "Ganha")]
    [InlineData("ultimo_marcar", "fora", "1-0", "1-2", "Ganha")]
    [InlineData("primeiro_marcar", "fora", "0-0", "0-1", "Ganha")]
    public void Liquida_pelo_placar_de_cada_periodo(string tipo, string opcao, string intervalo, string final, string esperado)
    {
        var (ic, @if) = Placar(intervalo);
        var (fc, ff) = Placar(final);
        var (res, fora) = AvaliadorMercado.Padrao.Avaliar(tipo, opcao, new PlacarFinal(fc, ff, IntervaloCasa: ic, IntervaloFora: @if));
        fora.Should().BeFalse();
        res.Should().Be(esperado == "Ganha" ? ResultadoSelecao.Ganha : ResultadoSelecao.Perdida);
    }

    [Theory]
    [InlineData("primeiro_tempo_primeiro_marcar", "casa", "1-1", "1-1")] // os dois marcaram no 1o tempo: ordem dos gols
    [InlineData("primeiro_marcar", "casa", "1-1", "2-1")]
    [InlineData("primeiro_tempo_1x2", "casa", null, "1-0")]              // sem intervalo
    [InlineData("tempos_gol_em_ambos", "sim", "3-0", "1-0")]             // intervalo incoerente com o final
    public void Sem_dado_suficiente_fica_fora_de_escopo(string tipo, string opcao, string? intervalo, string final)
    {
        var (fc, ff) = Placar(final);
        var ht = intervalo is null ? ((int, int)?)null : Placar(intervalo);
        AvaliadorMercado.Padrao.Avaliar(tipo, opcao, new PlacarFinal(fc, ff, IntervaloCasa: ht?.Item1, IntervaloFora: ht?.Item2))
            .ForaDeEscopo.Should().BeTrue();
    }

    // ---------- intervalo vindo do feed ----------

    [Fact]
    public void Resultado_do_feed_traz_o_intervalo_do_p1_quando_coerente()
    {
        static OiPlacar Scores(string p1) => JsonSerializer.Deserialize<OiPlacar>(
            """{"home": 2, "away": 1, "periods": {"p1": """ + p1 + """, "ft": {"home": 2, "away": 1}}}""")!;

        var ok = ResultadoOddsApiIo.Encerramento(new FixtureId("oi-1"), Esportes.Futebol, "settled", Scores("""{"home": 1, "away": 1}"""), Agora)!;
        (ok.IntervaloCasa, ok.IntervaloFora).Should().Be((1, 1));

        var incoerente = ResultadoOddsApiIo.Encerramento(new FixtureId("oi-1"), Esportes.Futebol, "settled", Scores("""{"home": 3, "away": 0}"""), Agora)!;
        incoerente.IntervaloCasa.Should().BeNull();
        (incoerente.PlacarCasa, incoerente.PlacarFora).Should().Be((2, 1));

        var basquete = ResultadoOddsApiIo.Encerramento(new FixtureId("oi-1"), Esportes.Basquete, "settled", Scores("""{"home": 1, "away": 1}"""), Agora)!;
        basquete.IntervaloCasa.Should().BeNull("so futebol tem mercado de tempo");
    }

    // ---------- auxiliares ----------

    private static (int, int) Placar(string s) => (int.Parse(s.Split('-')[0]), int.Parse(s.Split('-')[1]));

    /// <summary>A referencia justa do 1x2 publicada (para recalibrar o mesmo modelo no teste).</summary>
    private static Referencia CalibracaoRef(LoteOddsApiIo r)
    {
        var a = r.Ancoras.Single(x => x.Tipo == "1x2");
        return new Referencia(a.Nivel, a.Casas, [Justa(r, "1x2", "casa"), Justa(r, "1x2", "empate"), Justa(r, "1x2", "fora")], null);
    }

    private static IReadOnlyList<(decimal Linha, Referencia Ref)> Totais(LoteOddsApiIo r)
    {
        var a = r.Ancoras.Single(x => x.Tipo == "total_gols_2.5");
        return [(2.5m, new Referencia(a.Nivel, a.Casas, [Justa(r, "total_gols_2.5", "mais"), Justa(r, "total_gols_2.5", "menos")], null))];
    }

    private static IReadOnlyList<(decimal Linha, Referencia Ref)> TotaisHt(LoteOddsApiIo r)
    {
        var p = Devig.DeOdds([1.40m, 2.90m], new PrecificacaoOpcoes().MetodoDevig);
        return [(0.5m, new Referencia(NivelReferencia.Unica, ["Bet365"], [p[0], p[1]], null))];
    }
}
