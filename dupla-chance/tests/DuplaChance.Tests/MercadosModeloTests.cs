using System.Text.Json;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.OddsApiIo;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Orquestrador;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;
using PlacarFinal = DuplaChance.Orquestrador.PlacarFinal;

namespace DuplaChance.Tests;

// Fase B: DC/Empate anula do 1x2 justo, mercados de gols pelo modelo (preco e liquidacao pela mesma funcao),
// linhas principais, handicap europeu e mercados de tempo (grade), sem Specials/props/"no latency".
public sealed class MercadosModeloTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private const string Recente = "2026-12-15T11:55:00Z";
    private static readonly LigaResolvida Epl = new("england-premier-league", "soccer_epl", "Premier League", "Inglaterra", "premier-league");

    private readonly ITestOutputHelper _saida;
    public MercadosModeloTests(ITestOutputHelper saida) => _saida = saida;

    // Betfair: 1x2 e Totals 2.5 liquidos; Ambas marcam com GBP 66 (iliquido). Bet365: o catalogo pre-jogo amplo.
    private static string Jogo(string ambasCasado = "66") => $$"""
    {
      "id": 77, "home": "Arsenal", "away": "Chelsea", "date": "2026-12-16T20:00:00Z", "status": "pending",
      "league": {"name": "England - Premier League", "slug": "england-premier-league"},
      "bookmakers": {
        "Bet365": [
          {"name": "ML", "updatedAt": "{{Recente}}", "odds": [{"home": "2.10", "draw": "3.40", "away": "3.50"}]},
          {"name": "Double Chance", "updatedAt": "{{Recente}}", "odds": [{"1X": "1.30", "12": "1.36", "X2": "1.72"}]},
          {"name": "Both Teams To Score", "updatedAt": "{{Recente}}", "odds": [{"yes": "1.80", "no": "1.95"}]},
          {"name": "Totals", "updatedAt": "{{Recente}}", "odds": [
            {"hdp": 0.5, "over": "1.05", "under": "9.00"}, {"hdp": 1.5, "over": "1.30", "under": "3.40"},
            {"hdp": 2.25, "over": "1.80", "under": "2.00"}, {"hdp": 2.5, "over": "1.95", "under": "1.85"},
            {"hdp": 3.5, "over": "3.10", "under": "1.36"}, {"hdp": 4.5, "over": "5.50", "under": "1.12"}, {"hdp": 5.5, "over": "11.0", "under": "1.03"}]},
          {"name": "Spread", "updatedAt": "{{Recente}}", "odds": [
            {"hdp": -2.5, "home": "6.80", "away": "1.10"}, {"hdp": -1, "home": "3.40", "away": "1.32"},
            {"hdp": -0.75, "home": "2.70", "away": "1.45"}, {"hdp": -0.5, "home": "2.10", "away": "1.75"},
            {"hdp": 0, "home": "1.50", "away": "2.55"}, {"hdp": 0.5, "home": "1.30", "away": "3.50"}]},
          {"name": "European Handicap", "updatedAt": "{{Recente}}", "odds": [
            {"hdp": -1, "home": "4.50", "draw": "4.00", "away": "1.66"}, {"hdp": 1, "home": "1.28", "draw": "5.50", "away": "8.00"}]},
          {"name": "ML HT", "updatedAt": "{{Recente}}", "odds": [{"home": "2.80", "draw": "2.10", "away": "4.00"}]},
          {"name": "Totals HT", "updatedAt": "{{Recente}}", "odds": [{"hdp": 0.5, "over": "1.40", "under": "2.90"}, {"hdp": 0.75, "over": "1.60", "under": "2.30"}]},
          {"name": "Half Time / Full Time", "updatedAt": "{{Recente}}", "odds": [
            {"label": "Home / Home", "odds": "3.40"}, {"label": "Home / Draw", "odds": "15.0"}, {"label": "Home / Away", "odds": "29.0"},
            {"label": "Draw / Home", "odds": "5.00"}, {"label": "Draw / Draw", "odds": "5.25"}, {"label": "Draw / Away", "odds": "6.50"},
            {"label": "Away / Home", "odds": "26.0"}, {"label": "Away / Draw", "odds": "15.0"}, {"label": "Away / Away", "odds": "5.50"}]},
          {"name": "Specials", "updatedAt": "{{Recente}}", "odds": [{"label": "To Win From Behind (1)", "hdp": 1, "home": "2.625"}]},
          {"name": "Player Props", "updatedAt": "{{Recente}}", "odds": [{"label": "Bukayo Saka (Shots)", "hdp": 1.5, "over": "1.80", "under": "1.95"}]}
        ],
        "Bet365 (no latency)": [
          {"name": "ML", "updatedAt": "{{Recente}}", "odds": [{"home": "1.50", "draw": "4.00", "away": "6.00"}]}
        ],
        "Betfair Exchange": [
          {"name": "ML", "updatedAt": "{{Recente}}", "odds": [
            {"orderBook": {"marketMatched": 184000}, "home": "2.20", "layHome": "2.22", "draw": "3.55", "layDraw": "3.60", "away": "3.70", "layAway": "3.75"}]},
          {"name": "Both Teams To Score", "updatedAt": "{{Recente}}", "odds": [
            {"orderBook": {"marketMatched": {{ambasCasado}}}, "yes": "1.86", "layYes": "1.88", "no": "2.12", "layNo": "2.16"}]},
          {"name": "Totals", "updatedAt": "{{Recente}}", "odds": [
            {"orderBook": {"marketMatched": 31000}, "hdp": 2.5, "over": "2.02", "layOver": "2.04", "under": "1.96", "layUnder": "1.98"}]}
        ]
      }
    }
    """;

    private static OiEventoOdds Evento(string json) => JsonSerializer.Deserialize<OiEventoOdds>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static LoteOddsApiIo Montar(string json, Action<OddsApiIoOpcoes>? ajuste = null, params string[] invalidas)
    {
        var o = new OddsApiIoOpcoes { ApiKey = "x" };
        ajuste?.Invoke(o);
        var ctx = new ContextoMapeamento(Agora, o, o.Referencia.Niveis(), new HashSet<string>(invalidas),
            new Precificador(Options.Create(new PrecificacaoOpcoes())));
        return OddsApiIoMapeador.MontarLote([(Evento(json), Epl)], ctx);
    }

    private static decimal Justa(LoteOddsApiIo r, string sel) => r.Lote.Precos.Single(p => p.SelectionId.Value == sel).ProbabilidadeJusta!.Value;

    private static IReadOnlyList<decimal> Justas(LoteOddsApiIo r, string tipo)
        => r.Lote.Selecoes.Where(s => s.MarketId.Value == $"oi-77:{tipo}").Select(s => Justa(r, s.Id.Value)).ToList();

    // ---------- DC e Empate anula do 1x2 justo ----------

    [Fact]
    public void As_tres_duplas_chances_reconstroem_o_1x2_justo_e_o_empate_anula_sai_do_1x2()
    {
        var r = Montar(Jogo());
        var x = Justas(r, "1x2");
        var dc = Justas(r, "dupla_chance");
        // 1 = (1X + 12 - X2) / 2; X = (1X + X2 - 12) / 2; 2 = (12 + X2 - 1X) / 2 (com o arredondamento de 6 casas).
        ((dc[0] + dc[1] - dc[2]) / 2).Should().BeApproximately(x[0], 0.000002m);
        ((dc[0] + dc[2] - dc[1]) / 2).Should().BeApproximately(x[1], 0.000002m);
        ((dc[1] + dc[2] - dc[0]) / 2).Should().BeApproximately(x[2], 0.000002m);
        dc.Sum().Should().BeApproximately(2m, 0.000003m);

        var dnb = Justas(r, "empate_anula");
        dnb[0].Should().BeApproximately(x[0] / (x[0] + x[2]), 0.000002m);
        dnb.Sum().Should().BeApproximately(1m, 0.000002m);

        // A nativa (chaves 1X/12/X2 da Bet365) so entra como sanity-check.
        var a = r.Ancoras.Single(x2 => x2.Tipo == "dupla_chance");
        a.DerivadaDe1x2.Should().BeTrue();
        a.DesvioNativa.Should().NotBeNull().And.BeLessThan(0.05m);
        _saida.WriteLine($"desvio DC derivada vs nativa: {a.DesvioNativa:0.0000}");
    }

    [Fact]
    public void Com_1x2_de_varejo_o_Shin_e_a_base_da_DC()
    {
        var r = Montar(Jogo(), null, "Betfair Exchange");
        var shin = Devig.DeOdds([2.10m, 3.40m, 3.50m], MetodoDevig.Shin);
        var dc = Justas(r, "dupla_chance");
        dc[0].Should().BeApproximately(shin[0] + shin[1], 0.000002m);
        dc[2].Should().BeApproximately(shin[1] + shin[2], 0.000002m);
        r.Ancoras.Single(a => a.Tipo == "dupla_chance").Tier.Should().Be(TierAncora.Varejo);
    }

    // ---------- modelo de gols ----------

    [Fact]
    public void Mercados_do_modelo_sao_consistentes_entre_si_e_com_o_1x2()
    {
        var r = Montar(Jogo());
        var x = Justas(r, "1x2");
        decimal Soma(string tipo) => Justas(r, tipo).Sum();
        decimal J(string tipo, string op) => Justa(r, $"oi-77:{tipo}:{op}");

        foreach (var tipo in new[] { "placar_exato", "gols_exatos", "faixa_gols", "margem_vitoria", "times_marcam", "par_impar", "primeiro_marcar", "ultimo_marcar" })
            Soma(tipo).Should().BeApproximately(1m, 0.00001m, tipo);
        foreach (var tipo in new[] { "sem_sofrer_casa", "sem_sofrer_fora", "total_casa_0.5", "total_casa_1.5", "total_fora_2.5" })
            Soma(tipo).Should().BeApproximately(1m, 0.00001m, tipo);

        // O modelo reproduz o 1x2 justo (calibrado nele).
        var casa = J("margem_vitoria", "casa-1") + J("margem_vitoria", "casa-2") + J("margem_vitoria", "casa-3+");
        casa.Should().BeApproximately(x[0], 0.003m);
        J("margem_vitoria", "empate").Should().BeApproximately(x[1], 0.003m);

        // Identidades do placar.
        J("sem_sofrer_casa", "sim").Should().BeApproximately(J("total_fora_0.5", "menos"), 0.000002m);
        J("sem_sofrer_fora", "sim").Should().BeApproximately(J("total_casa_0.5", "menos"), 0.000002m);
        J("primeiro_marcar", "nenhum").Should().BeApproximately(J("placar_exato", "0-0"), 0.000002m);
        J("times_marcam", "nenhum").Should().BeApproximately(J("gols_exatos", "0"), 0.000002m);
        (J("gols_exatos", "0") + J("gols_exatos", "1")).Should().BeApproximately(J("faixa_gols", "0-1"), 0.000002m);
        (J("times_marcam", "so_casa") + J("times_marcam", "nenhum")).Should().BeApproximately(J("sem_sofrer_casa", "sim"), 0.000002m);

        // Ambas marcam (Betfair com GBP 66: iliquido) caiu para o MODELO, nao para a Bet365.
        r.Ancoras.Single(a => a.Tipo == "ambas_marcam").Fonte.Should().Be("exchange(Betfair Exchange) via modelo de gols");
        J("ambas_marcam", "sim").Should().BeApproximately(J("times_marcam", "ambos"), 0.000002m);
    }

    // A grade do placar exato fica completa (0-0..4-4 + outro); a tela desabilita a celula com odd acima de
    // Risco:OddMaximaPorSelecao (GET /api/risco/limites). Toda celula CLICAVEL (odd <= cap) passa no risco sem recusa
    // por odd maxima; as acima do cap seriam recusadas, por isso ficam cinza.
    [Fact]
    public void Nenhuma_celula_clicavel_do_placar_exato_e_recusada_pela_odd_maxima_por_selecao()
    {
        var r = Montar(Jogo());
        var cap = new DuplaChance.Risco.ParametrosRisco().OddMaximaPorSelecao;
        cap.Should().Be(500m);
        var risco = new DuplaChance.Risco.RiskEvaluator(Options.Create(new DuplaChance.Risco.ParametrosRisco()));
        var celulas = r.Lote.Selecoes.Where(s => s.MarketId.Value == "oi-77:placar_exato")
            .Select(s => r.Lote.Precos.Single(p => p.SelectionId == s.Id)).ToList();
        celulas.Should().HaveCount(26, "grade completa: 25 placares + outro");

        RiskDecision Simples(decimal odd) => risco.Avaliar(new BetContext(
            new BetSlipInput(new ClientId(Guid.NewGuid()), BetType.Simples, [], new Money(1m), "req"), odd, [odd]));

        var clicaveis = celulas.Where(c => c.Odd <= cap).ToList();
        clicaveis.Should().NotBeEmpty();
        foreach (var c in clicaveis)
        {
            var d = Simples(c.Odd);
            (d.Motivo ?? "").Should().NotContain("máxima por seleção", c.SelectionId.Value);
            d.Resultado.Should().NotBe(RiskOutcome.Recusar, c.SelectionId.Value);
        }
        foreach (var c in celulas.Where(c => c.Odd > cap))
            Simples(c.Odd).Motivo.Should().Contain("máxima por seleção (500)");
        _saida.WriteLine($"placar exato: {clicaveis.Count}/26 clicaveis; maior odd {celulas.Max(c => c.Odd):0.00}");
    }

    [Fact]
    public void Ambas_marcam_com_exchange_liquido_e_sharp_direto()
    {
        var r = Montar(Jogo(ambasCasado: "2400"));
        r.Ancoras.Single(a => a.Tipo == "ambas_marcam").Fonte.Should().Be("exchange(Betfair Exchange)");
    }

    // Preco e liquidacao pela mesma funcao: em todo placar, exatamente uma opcao de cada mercado exclusivo ganha, e o
    // AvaliadorPorPlacar (liquidacao) bate com ModeloGols.DesfechoMercado (preco).
    [Fact]
    public void Liquidacao_pelo_placar_bate_com_o_modelo_em_todo_placar()
    {
        var r = Montar(Jogo());
        var doModelo = r.Ancoras.Where(a => a.DoModelo || a.DerivadaDe1x2).Select(a => a.Mercado).ToHashSet();
        // Os de tempo liquidam pelo placar de cada periodo (MercadosTempoModeloTests); aqui so os do placar final.
        var mercados = r.Lote.Mercados.Where(m => doModelo.Contains(m.Id) && m.Tipo is not ("primeiro_marcar" or "ultimo_marcar")
            && !ModeloTempos.Coberta(m.Tipo, r.Lote.Selecoes.First(s => s.MarketId == m.Id).Id.Value[(m.Id.Value.Length + 1)..])).ToList();
        mercados.Should().HaveCountGreaterThan(10);
        var av = new AvaliadorPorPlacar();
        for (var c = 0; c <= 7; c++)
            for (var f = 0; f <= 7; f++)
                foreach (var m in mercados)
                {
                    var ops = r.Lote.Selecoes.Where(s => s.MarketId == m.Id).Select(s => s.Id.Value[(m.Id.Value.Length + 1)..]).ToList();
                    var res = ops.Select(op => av.Avaliar(m.Tipo, op, new PlacarFinal(c, f))).ToList();
                    res.Should().OnlyContain(x => x != null, $"{m.Tipo} {c}-{f}");
                    for (var i = 0; i < ops.Count; i++)
                    {
                        var d = ModeloGols.DesfechoMercado(m.Tipo, ops[i], c, f);
                        var esperado = d switch { DesfechoPerna.Ganha => ResultadoSelecao.Ganha, DesfechoPerna.Perde => ResultadoSelecao.Perdida, _ => ResultadoSelecao.Devolvida };
                        res[i].Should().Be(esperado, $"{m.Tipo}:{ops[i]} em {c}-{f}");
                    }
                    if (m.Tipo is not ("dupla_chance" or "empate_anula") && !m.Tipo.StartsWith("total_", StringComparison.Ordinal))
                        res.Count(x => x == ResultadoSelecao.Ganha).Should().Be(1, $"{m.Tipo} em {c}-{f}");
                }
    }

    [Theory]
    [InlineData(0, 0, "nenhum", "Won")]
    [InlineData(0, 0, "casa", "Lost")]
    [InlineData(2, 0, "casa", "Won")]
    [InlineData(0, 3, "fora", "Won")]
    [InlineData(0, 3, "nenhum", "Lost")]
    public void Primeiro_e_ultimo_a_marcar_liquidam_pelo_placar_quando_ele_decide(int c, int f, string op, string esperado)
    {
        foreach (var tipo in new[] { "primeiro_marcar", "ultimo_marcar" })
        {
            var (res, fora) = AvaliadorMercado.Padrao.Avaliar(tipo, op, new PlacarFinal(c, f));
            fora.Should().BeFalse();
            res.Resultado.ToString().Should().Be(esperado);
        }
    }

    [Fact]
    public void Primeiro_a_marcar_com_os_dois_marcando_vai_para_o_grade_com_side_none_para_nenhum()
    {
        AvaliadorMercado.Padrao.Avaliar("primeiro_marcar", "casa", new PlacarFinal(2, 1)).ForaDeEscopo.Should().BeTrue();
        var porta = Porta();
        porta.Atende("oi-77", "primeiro_marcar").Should().BeTrue();
        porta.Pedido(new SelecaoGradeExterna("1", "oi-77", "primeiro_marcar", "nenhum"))
            .Should().BeEquivalentTo(new OiSelecaoGrade("1", 77, "First Team To Score", "none"));
        porta.Pedido(new SelecaoGradeExterna("2", "oi-77", "ultimo_marcar", "fora"))!.Market.Should().Be("Last Team To Score");
    }

    // ---------- linhas principais ----------

    [Fact]
    public void Pre_jogo_publica_so_as_linhas_principais_sem_quarto()
    {
        var r = Montar(Jogo());
        r.Lote.Mercados.Select(m => m.Tipo).Where(t => t.StartsWith("total_gols_", StringComparison.Ordinal))
            .Should().BeEquivalentTo("total_gols_1.5", "total_gols_2.5", "total_gols_3.5", "total_gols_4.5");
        r.Lote.Mercados.Select(m => m.Tipo).Where(t => t.StartsWith("handicap_", StringComparison.Ordinal))
            .Should().BeEquivalentTo("handicap_-1.0", "handicap_-0.5", "handicap_0.0", "handicap_+0.5");
        // Totais .5 de varejo com 1x2 sharp: pelo modelo; a 2.5 (Betfair liquido) e sharp direto.
        r.Ancoras.Single(a => a.Tipo == "total_gols_3.5").DoModelo.Should().BeTrue();
        r.Ancoras.Single(a => a.Tipo == "total_gols_2.5").Fonte.Should().Be("exchange(Betfair Exchange)");
    }

    [Fact]
    public void Linhas_principais_sao_configuraveis_e_vazio_volta_as_N_mais_proximas_com_quarto()
    {
        var r = Montar(Jogo(), o => { o.LinhasTotaisPreJogo = ""; o.LinhasHandicapPreJogo = ""; });
        r.Lote.Mercados.Select(m => m.Tipo).Where(t => t.StartsWith("total_gols_", StringComparison.Ordinal))
            .Should().BeEquivalentTo("total_gols_1.5", "total_gols_2.25", "total_gols_2.5");
        var so2 = Montar(Jogo(), o => o.LinhasTotaisPreJogo = "2.5");
        so2.Lote.Mercados.Count(m => m.Tipo.StartsWith("total_gols_", StringComparison.Ordinal)).Should().Be(1);
    }

    // ---------- B3: handicap europeu e mercados de tempo; B5: sem Specials/props/no latency ----------

    [Fact]
    public void Handicap_europeu_e_varejo_Shin_e_liquida_pelo_placar()
    {
        var r = Montar(Jogo());
        var shin = Devig.DeOdds([4.50m, 4.00m, 1.66m]);
        Justas(r, "hcp_europeu_-1").Should().Equal(shin.Select(x => Math.Round(x, 6)));
        r.Ancoras.Single(a => a.Tipo == "hcp_europeu_-1").Fonte.Should().Be("varejo(Bet365)");
        // Arsenal -1: 2-1 = empate no handicap; 3-1 = casa; 1-1 = fora.
        AvaliadorMercado.Padrao.Avaliar("hcp_europeu_-1", "empate", new PlacarFinal(2, 1)).Resultado.Should().Be(ResultadoSelecao.Ganha);
        AvaliadorMercado.Padrao.Avaliar("hcp_europeu_-1", "casa", new PlacarFinal(3, 1)).Resultado.Should().Be(ResultadoSelecao.Ganha);
        AvaliadorMercado.Padrao.Avaliar("hcp_europeu_-1", "fora", new PlacarFinal(1, 1)).Resultado.Should().Be(ResultadoSelecao.Ganha);
    }

    [Fact]
    public void Mercados_de_tempo_saem_com_LiquidacaoExterna_e_vao_para_o_grade()
    {
        var r = Montar(Jogo());
        var tipos = r.Lote.Mercados.Select(m => m.Tipo).ToList();
        tipos.Should().Contain(["primeiro_tempo_1x2", "primeiro_tempo_total_0.5", "intervalo_final"]);
        tipos.Should().NotContain("primeiro_tempo_total_0.75");
        Justas(r, "intervalo_final").Should().HaveCount(9).And.Subject.Sum().Should().BeApproximately(1m, 0.00001m);
        r.Lote.Selecoes.Single(s => s.Id.Value == "oi-77:intervalo_final:empate-casa").Rotulo.Should().Be("Empate / Arsenal");

        // O placar final nao liquida: fora de escopo -> grade.
        AvaliadorMercado.Padrao.Avaliar("intervalo_final", "empate-casa", new PlacarFinal(2, 1)).ForaDeEscopo.Should().BeTrue();
        AvaliadorMercado.Padrao.Avaliar("primeiro_tempo_total_0.5", "mais", new PlacarFinal(2, 1)).ForaDeEscopo.Should().BeTrue();
        var porta = Porta();
        porta.Pedido(new SelecaoGradeExterna("1", "oi-77", "intervalo_final", "empate-casa"))
            .Should().BeEquivalentTo(new OiSelecaoGrade("1", 77, "Half Time / Full Time", "draw/home"));
        porta.Pedido(new SelecaoGradeExterna("2", "oi-77", "primeiro_tempo_total_0.5", "mais"))
            .Should().BeEquivalentTo(new OiSelecaoGrade("2", 77, "Totals HT", "over", 0.5m));
        porta.Pedido(new SelecaoGradeExterna("3", "oi-77", "primeiro_tempo_1x2", "empate"))
            .Should().BeEquivalentTo(new OiSelecaoGrade("3", 77, "ML HT", "draw"));

        // Sem grade: o que o placar por periodo nao decide sempre (intervalo/final cotado pelo feed, 1o a marcar) sai; os de
        // tempo DO MODELO ficam (liquidam pelo intervalo + final).
        var sem = Montar(Jogo(), o => o.LiquidacaoExterna = false);
        sem.Lote.Mercados.Should().NotContain(m => m.Tipo == "intervalo_final" || m.Tipo == "primeiro_marcar"
            || m.Tipo == ModeloTempos.TipoPrimeiroMarcarPrimeiroTempo);
        sem.Lote.Mercados.Should().Contain(m => m.Tipo == "primeiro_tempo_1x2");
        var semModeloTempo = Montar(Jogo(), o => { o.LiquidacaoExterna = false; o.MercadosTempoModelo = false; });
        semModeloTempo.Lote.Mercados.Should().NotContain(m => m.Tipo.StartsWith("primeiro_tempo_", StringComparison.Ordinal)
            || m.Tipo.StartsWith("tempos_", StringComparison.Ordinal));
        sem.Lote.Mercados.Should().Contain(m => m.Tipo == "placar_exato", "placar exato liquida pelo placar");
    }

    [Fact]
    public void Specials_props_de_futebol_e_Bet365_no_latency_sao_ignorados()
    {
        var r = Montar(Jogo(), o => o.Props = true);
        r.Lote.Mercados.Should().NotContain(m => m.Tipo.StartsWith("prop_", StringComparison.Ordinal) || m.Nome.Contains("Behind"));
        r.Ancoras.Should().NotContain(a => a.Casas.Contains("Bet365 (no latency)"));
        new OddsApiIoOpcoes().Bookmakers.Should().NotContain("no latency");
        new OddsApiIoOpcoes().MercadosAtivos()["football"].Should().NotContain("Specials").And.NotContain("Player Props");
    }

    [Fact]
    public void Ao_vivo_nao_publica_os_mercados_do_modelo()
    {
        var o = new OddsApiIoOpcoes { ApiKey = "x" };
        var ctx = new ContextoMapeamento(new DateTimeOffset(2026, 12, 15, 11, 56, 0, TimeSpan.Zero), o, o.Referencia.Niveis(), new HashSet<string>(), new Precificador(Options.Create(new PrecificacaoOpcoes())));
        var e = Evento(Jogo());
        var jogo = OddsApiIoMapeador.MapearJogo(e, Epl);
        List<Market> mercados = []; List<Selection> sel = []; List<Price> precos = []; List<AncoraMercado> anc = [];
        OddsApiIoMapeador.MapearMercados(jogo, e, ctx, mercados, sel, precos, anc, aoVivo: true, placar: (0, 0));
        mercados.Select(m => m.Tipo).Should().NotContain(["placar_exato", "gols_exatos", "hcp_europeu_-1", "primeiro_tempo_1x2"]);
        mercados.Select(m => m.Tipo).Should().Contain(["1x2", "dupla_chance", "empate_anula"]);
    }

    // D1: a Double Chance da Bet365 vem com chaves 1X/12/X2; o diagnostico contava 0 (falso negativo).
    [Fact]
    public void Diagnostico_conta_a_DC_da_Bet365_com_chaves_1X_12_X2_e_aplica_o_gate_de_volume()
    {
        var cob = DiagnosticoOddsApiIo.Cobertura("football", ["Double Chance", "Both Teams To Score", "ML"],
            ["Bet365", "Betfair Exchange"], [Evento(Jogo())], new ReferenciaOpcoes());
        cob.Single(c => c.Mercado == "Double Chance").PrecificadoPorCasa["Bet365"].Should().Be(1);
        cob.Single(c => c.Mercado == "Both Teams To Score").BetfairLiquido.Should().Be(0, "GBP 66 casados < 500");
        cob.Single(c => c.Mercado == "ML").BetfairLiquido.Should().Be(1);
    }

    private static LiquidacaoExternaOddsApiIo Porta()
    {
        var o = new OddsApiIoOpcoes { ApiKey = "x" };
        var cliente = new OddsApiIoClient(new FabricaNula(), Options.Create(o), TimeProvider.System);
        return new LiquidacaoExternaOddsApiIo(cliente, Options.Create(o), NullLogger<LiquidacaoExternaOddsApiIo>.Instance);
    }

    private sealed class FabricaNula : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
