using DuplaChance.Ingestao;
using DuplaChance.Ingestao.OddsApiIo;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace DuplaChance.Tests;

// Precificacao fiel (Fase A): de-vig de Shin/potencia, referencia do exchange pelo order book (microprice +
// gate de volume casado), margem com inclinacao favorito-azarao e teto de pagamento.
public sealed class PrecificacaoFielTests
{
    private readonly ITestOutputHelper _saida;
    public PrecificacaoFielTests(ITestOutputHelper saida) => _saida = saida;

    private static double[] Pi(params double[] odds) => odds.Select(o => 1 / o).ToArray();

    // ---------- A2: de-vig ----------

    public static TheoryData<double[]> Books => new()
    {
        new[] { 2.6, 2.4, 4.3 },
        new[] { 1.909, 3.80, 3.75 },     // Bet365 ML real (levantamento odds-api.io)
        new[] { 1.10, 9.0, 21.0 },       // favorito pesado
        new[] { 1.85, 1.95 },            // 2 vias
        new[] { 1.30, 3.40 },
        new[] { 4.5, 4.0, 3.2, 5.0, 8.0 },
    };

    [Theory]
    [MemberData(nameof(Books))]
    public void Shin_e_potencia_somam_1_e_z_fica_em_0_1(double[] odds)
    {
        var shin = Devig.Shin(Pi(odds), out var z);
        shin.Sum().Should().BeApproximately(1, 1e-9);
        z.Should().BeInRange(0, 1);
        z.Should().BeGreaterThan(0, "book com overround tem insider > 0");
        shin.Should().OnlyContain(p => p > 0 && p < 1);

        var pot = Devig.Potencia(Pi(odds), out var k);
        pot.Sum().Should().BeApproximately(1, 1e-9);
        k.Should().BeGreaterThanOrEqualTo(1);

        foreach (var m in Enum.GetValues<MetodoDevig>())
            Devig.DeOdds(odds.Select(o => (decimal)o).ToList(), m).Sum().Should().BeApproximately(1m, 0.000001m);
    }

    // Referencia publicada: README do pacote python "shin" (github.com/mberk/shin, Maurice Berk), exemplo
    // shin.calculate_implied_probabilities([2.6, 2.4, 4.3]) ->
    //   [0.37299406033208965, 0.4047794109200184, 0.2222265287474275].
    [Fact]
    public void Shin_reproduz_o_exemplo_publicado_do_pacote_shin()
    {
        var p = Devig.Shin(Pi(2.6, 2.4, 4.3), out var z);
        p[0].Should().BeApproximately(0.37299406033208965, 1e-9);
        p[1].Should().BeApproximately(0.4047794109200184, 1e-9);
        p[2].Should().BeApproximately(0.2222265287474275, 1e-9);
        z.Should().BeApproximately(0.01694, 0.00001);
    }

    // Shin corrige o vies favorito-azarao: tira MAIS probabilidade do azarao do que o proporcional e, como
    // a soma e 1, devolve ao favorito. (O proporcional supervaloriza o azarao.)
    [Fact]
    public void Shin_tira_mais_do_azarao_e_menos_do_favorito_que_o_proporcional_num_book_enviesado()
    {
        var pi = Pi(1.10, 9.0, 21.0);
        var prop = Devig.Proporcional(pi);
        var shin = Devig.Shin(pi, out _);
        shin[2].Should().BeLessThan(prop[2], "azarao (21.0)");
        shin[1].Should().BeLessThan(prop[1], "empate (9.0)");
        shin[0].Should().BeGreaterThan(prop[0], "favorito (1.10)");
        var pot = Devig.Potencia(pi, out _);
        pot[2].Should().BeLessThan(prop[2]);
        pot[0].Should().BeGreaterThan(prop[0]);
    }

    [Fact]
    public void Book_equilibrado_de_2_vias_sai_igual_em_todos_os_metodos()
    {
        foreach (var m in Enum.GetValues<MetodoDevig>())
            Devig.DeOdds([1.90m, 1.90m], m).Should().Equal(0.5m, 0.5m);
    }

    [Fact]
    public void Dupla_chance_alvo_2_e_book_sem_margem_vao_pelo_proporcional()
    {
        var dc = Devig.DeOdds([1.30m, 1.36m, 1.72m], MetodoDevig.Shin, 2m);
        var prop = Devig.DeOdds([1.30m, 1.36m, 1.72m], MetodoDevig.Proporcional, 2m);
        dc.Should().Equal(prop);
        dc.Sum().Should().BeApproximately(2m, 0.000001m);

        // Meio do exchange com soma < 1: nao ha margem a tirar, so normaliza.
        Devig.Normalizar([0.49m, 0.49m], MetodoDevig.Shin).Should().Equal(0.5m, 0.5m);
    }

    [Fact]
    public void Antes_e_depois_num_mercado_real_Bet365_ML()
    {
        decimal[] odds = [1.909m, 3.80m, 3.75m];
        var prop = Devig.DeOdds(odds, MetodoDevig.Proporcional);
        var shin = Devig.DeOdds(odds, MetodoDevig.Shin);
        var pot = Devig.DeOdds(odds, MetodoDevig.Potencia);
        for (var i = 0; i < 3; i++)
            _saida.WriteLine($"odd {odds[i]}: prop {prop[i]:0.0000}  shin {shin[i]:0.0000}  potencia {pot[i]:0.0000}");
        shin[0].Should().BeGreaterThan(prop[0]);
        shin[1].Should().BeLessThan(prop[1]);
    }

    // ---------- A1/A3: exchange pelo order book + gate de liquidez ----------

    private static readonly ReferenciaOpcoes Ref = new();

    private static Referencia Escolher(decimal? casado, IReadOnlyList<decimal>? tamBack = null, IReadOnlyList<decimal>? tamLay = null)
        => ReferenciaSemVig.Escolher([
            new("Bet365", [1.80m, 1.95m]),
            new("Betfair Exchange", [1.86m, 2.12m], Lay: [1.88m, 2.16m], Profundidade: tamBack, ProfundidadeLay: tamLay, Casado: casado)],
            Ref, Ref.Niveis())!;

    [Fact]
    public void Ambas_marcam_com_66_libras_casadas_NAO_ancora_como_sharp()
    {
        var r = Escolher(66m);
        r.Nivel.Should().Be(NivelReferencia.Unica);
        r.Tier.Should().Be(TierAncora.Varejo);
        r.Casas.Should().Equal("Bet365");
    }

    [Theory]
    [InlineData(null, false)]   // sem orderBook.marketMatched: nao da para saber -> iliquido
    [InlineData(499.99, false)]
    [InlineData(500.0, true)]   // default LiquidezMinimaExchange = 500
    [InlineData(184000.0, true)]
    public void Gate_de_volume_casado(double? casado, bool ancoraNoExchange)
    {
        var r = Escolher(casado is null ? null : (decimal)casado.Value);
        (r.Nivel == NivelReferencia.Exchange).Should().Be(ancoraNoExchange);
    }

    // Shin so em odd de casa: o midpoint do exchange (mercado eficiente) tem z ~0 (quase nada de "insider" a
    // corrigir), enquanto a casa de varejo no mesmo mercado tem z bem maior. O exchange vai por normalizacao simples.
    [Fact]
    public void Exchange_usa_normalizacao_simples_e_o_z_do_Shin_no_midpoint_sai_quase_0()
    {
        var ex = new CotacaoCasa("Betfair Exchange", [2.20m, 3.55m, 3.70m], Lay: [2.22m, 3.60m, 3.75m], Casado: 184000m);
        var meio = ReferenciaSemVig.ProbabilidadesExchange(ex, Ref)!;
        Devig.Shin(meio.Select(x => (double)x).ToArray(), out var zExchange);
        Devig.Shin(Pi(2.10, 3.40, 3.50), out var zBet365);
        zExchange.Should().BeLessThan(0.002);
        zBet365.Should().BeGreaterThan(10 * zExchange);

        var r = ReferenciaSemVig.Escolher([ex, new("Bet365", [2.10m, 3.40m, 3.50m])], Ref, Ref.Niveis(), metodo: MetodoDevig.Shin)!;
        r.Nivel.Should().Be(NivelReferencia.Exchange);
        r.Probabilidades.Should().Equal(Devig.Normalizar(meio, MetodoDevig.Proporcional));
    }

    [Fact]
    public void Gate_desligado_com_minimo_0_aceita_sem_volume()
    {
        var o = new ReferenciaOpcoes { LiquidezMinimaExchange = 0m };
        ReferenciaSemVig.Liquido(new("Betfair Exchange", [1.86m, 2.12m], Lay: [1.88m, 2.16m]), o).Should().BeTrue();
    }

    [Fact]
    public void Volume_alto_com_spread_largo_continua_iliquido()
    {
        ReferenciaSemVig.Liquido(new("Betfair Exchange", [1.86m, 2.12m], Lay: [2.00m, 2.16m], Casado: 1_000_000m), Ref)
            .Should().BeFalse("1.86/2.00 = 7.5% de spread > 5%");
    }

    [Fact]
    public void Microprice_pondera_pelo_tamanho_do_outro_lado()
    {
        var ex = new CotacaoCasa("Betfair Exchange", [2.00m, 2.00m], Lay: [2.04m, 2.04m],
            Profundidade: [1000m, 100m], ProfundidadeLay: [100m, 1000m], Casado: 5000m);
        var p = ReferenciaSemVig.ProbabilidadesExchange(ex, Ref)!;
        decimal pb = 1m / 2.00m, pl = 1m / 2.04m;
        // Muito back esperando na selecao 0 (pressao para encurtar): preco perto do lay (prob menor = 1/lay).
        p[0].Should().Be((pl * 1000m + pb * 100m) / 1100m);
        p[1].Should().Be((pl * 100m + pb * 1000m) / 1100m);
        p[0].Should().BeLessThan(p[1]);

        // Sem tamanhos: meio simples em probabilidade.
        var simples = ReferenciaSemVig.ProbabilidadesExchange(ex with { Profundidade = null, ProfundidadeLay = null }, Ref)!;
        simples[0].Should().Be((pb + pl) / 2m);

        ReferenciaSemVig.ProbabilidadesExchange(ex with { Casado = 66m }, Ref).Should().BeNull();
    }

    // ---------- A4: margem com inclinacao favorito-azarao ----------

    private static Precificador Precificador(decimal coef = 0.015m)
        => new(Options.Create(new PrecificacaoOpcoes { CoefSkewFavoritoAzarao = coef }));

    [Theory]
    [InlineData(FamiliaMercado.Resultado3Vias, TierAncora.Sharp)]
    [InlineData(FamiliaMercado.Resultado3Vias, TierAncora.Varejo)]
    [InlineData(FamiliaMercado.TotalGols, TierAncora.Sharp)]
    [InlineData(FamiliaMercado.AmbasMarcam, TierAncora.Varejo)]
    [InlineData(FamiliaMercado.Handicap, TierAncora.Sharp)]
    public void Margem_efetiva_e_decrescente_na_prob_e_em_p_0_5_bate_o_tier(FamiliaMercado familia, TierAncora tier)
    {
        var pr = Precificador();
        pr.MargemEfetiva(0.5m, familia, tier).Should().Be(pr.Margem(familia, tier));

        var anterior = decimal.MaxValue;
        for (var p = 0.01m; p <= 0.99m; p += 0.01m)
        {
            var m = pr.MargemEfetiva(p, familia, tier);
            m.Should().BeLessThanOrEqualTo(anterior, $"p={p}");
            m.Should().BeGreaterThanOrEqualTo(pr.Margem(familia, tier) / 2m, "piso = metade do tier");
            anterior = m;
        }

        var extra = pr.MargemEfetiva(0.10m, familia, tier) - pr.MargemEfetiva(0.50m, familia, tier);
        extra.Should().BeInRange(0.02m, 0.03m, "azarao de p~0.10 paga 2-3 pontos a mais");
    }

    [Fact]
    public void Coef_0_desliga_o_skew_e_a_odd_ofertada_usa_a_margem_efetiva()
    {
        var plano = Precificador(0m);
        plano.MargemEfetiva(0.10m, FamiliaMercado.Resultado3Vias, TierAncora.Sharp).Should().Be(0.06m);

        var pr = Precificador();
        var m = pr.MargemEfetiva(0.10m, FamiliaMercado.Resultado3Vias, TierAncora.Sharp);
        pr.Ofertar(0.10m, FamiliaMercado.Resultado3Vias, TierAncora.Sharp).Should().Be(Ingestao.Precificacao.Precificador.OddComMargem(0.10m, m));
        pr.Ofertar(0.10m, FamiliaMercado.Resultado3Vias, TierAncora.Sharp)
            .Should().BeLessThan(plano.Ofertar(0.10m, FamiliaMercado.Resultado3Vias, TierAncora.Sharp));
        pr.Ofertar(0.50m, FamiliaMercado.Resultado3Vias, TierAncora.Sharp)
            .Should().Be(plano.Ofertar(0.50m, FamiliaMercado.Resultado3Vias, TierAncora.Sharp));
    }

    [Fact]
    public void Mapeador_com_o_skew_default_publica_a_prob_justa_e_odd_com_margem_efetiva()
    {
        const string json = """
        {"id": 7, "home": "City", "away": "Luton", "date": "2026-12-16T20:00:00Z", "status": "pending",
         "league": {"name": "England - Premier League", "slug": "england-premier-league"},
         "bookmakers": {"Bet365": [
           {"name": "ML", "updatedAt": "2026-12-15T11:55:00Z", "odds": [{"home": "1.30", "draw": "5.50", "away": "9.00"}]}]}}
        """;
        var evento = System.Text.Json.JsonSerializer.Deserialize<OiEventoOdds>(json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var o = new OddsApiIoOpcoes { ApiKey = "x" };
        var pr = Precificador();
        var ctx = new ContextoMapeamento(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero), o, o.Referencia.Niveis(),
            new HashSet<string>(), pr);
        var r = OddsApiIoMapeador.MontarLote([(evento, new LigaResolvida("england-premier-league", "soccer_epl", "Premier League", "Inglaterra", "premier-league"))], ctx);

        var justas = Devig.DeOdds([1.30m, 5.50m, 9.00m]);
        var precos = new[] { "casa", "empate", "fora" }.Select(op => r.Lote.Precos.Single(p => p.SelectionId.Value == $"oi-7:1x2:{op}")).ToArray();
        for (var i = 0; i < 3; i++)
        {
            precos[i].ProbabilidadeJusta.Should().Be(Math.Round(justas[i], 6));
            precos[i].Odd.Should().Be(pr.Ofertar(justas[i], FamiliaMercado.Resultado3Vias, TierAncora.Varejo));
        }
        // O azarao paga proporcionalmente menos que o favorito (margem maior).
        var margemFora = 1m / (precos[2].Odd * justas[2]) - 1m;
        var margemCasa = 1m / (precos[0].Odd * justas[0]) - 1m;
        margemFora.Should().BeGreaterThan(margemCasa);
    }

    // ---------- A4 x Criar Aposta: calibracao usa a prob justa publicada ----------

    [Fact]
    public void Calibracao_do_Criar_Aposta_usa_a_prob_justa_e_nao_o_de_vig_da_odd_inclinada()
    {
        var verdadeiro = new ParametrosModeloGols(1.65, 1.05, -0.06);
        var m = ModeloGols.Matriz(verdadeiro);
        var (pc, pe, pf) = ModeloGols.Resultado(m);
        var pr = Precificador(0.05m); // skew forte para o efeito aparecer
        var agora = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

        LoteOdds Lote(bool comJusta)
        {
            var jogo = new FixtureId("j");
            var mercados = new List<Market>();
            var selecoes = new List<Selection>();
            var precos = new List<Price>();
            void Mercado(string tipo, FamiliaMercado fam, params (string Op, double P)[] ops)
            {
                var mid = new MarketId($"j:{tipo}");
                mercados.Add(new Market(mid, jogo, tipo, tipo, PriceState.Open));
                foreach (var (op, p) in ops)
                {
                    var sid = new SelectionId($"j:{tipo}:{op}");
                    selecoes.Add(new Selection(sid, mid, op));
                    precos.Add(new Price(sid, pr.Ofertar((decimal)p, fam, TierAncora.Sharp), PriceState.Open, 1, agora,
                        comJusta ? Math.Round((decimal)p, 6) : null));
                }
            }
            Mercado("1x2", FamiliaMercado.Resultado3Vias, ("casa", pc), ("empate", pe), ("fora", pf));
            var pm = ModeloGols.Mais(m, 2.5);
            Mercado("total_gols_2.5", FamiliaMercado.TotalGols, ("mais", pm), ("menos", 1 - pm));
            return new LoteOdds([new Fixture(jogo, "x", "A", "B", agora.AddHours(3), FixtureStatus.Scheduled)], mercados, selecoes, precos);
        }

        double ErroCasa(bool comJusta)
        {
            var relogio = new RelogioFixo(agora);
            var book = new PriceBook(relogio);
            book.Atualizar(Lote(comJusta), agora);
            var s = new CriarApostaService(book, new AjusteOddsFixo(), Options.Create(new CriarApostaOpcoes()), relogio);
            var (modelo, _) = s.Calibracao(book.ObterJogo(new FixtureId("j"))!)!.Value;
            var (c, _, _) = ModeloGols.Resultado(ModeloGols.Matriz(modelo));
            return Math.Abs(c - pc);
        }

        ErroCasa(comJusta: true).Should().BeLessThan(0.002);
        ErroCasa(comJusta: false).Should().BeGreaterThan(ErroCasa(comJusta: true), "o de-vig proporcional nao desfaz a inclinacao");
    }

    // ---------- A5: teto de pagamento ----------

    private static BetContext Ctx(BetType tipo, decimal valor, decimal odd) => new(
        new BetSlipInput(new ClientId(Guid.NewGuid()), tipo, new List<BetSelectionInput>(), new Money(valor), "req"), odd);

    // Valor por aposta afrouxado para isolar o teto de pagamento.
    private static RiskEvaluator Frouxo() => new(Options.Create(new ParametrosRisco { ValorMaximoPorAposta = 1_000_000m }));

    [Theory]
    [InlineData(BetType.Multipla)]
    [InlineData(BetType.CriarAposta)]
    public void Odd_combinada_acima_de_1000_e_barrada_com_mensagem_clara(BetType tipo)
    {
        var d = Frouxo().Avaliar(Ctx(tipo, 1m, 1000.01m));
        d.Resultado.Should().Be(RiskOutcome.Recusar);
        d.Motivo.Should().Contain("odd combinada 1000.01 acima do teto de pagamento (1000)");
        Frouxo().Avaliar(Ctx(tipo, 1m, 1000m)).Resultado.Should().NotBe(RiskOutcome.Recusar);
    }

    [Theory]
    [InlineData(BetType.Multipla)]
    [InlineData(BetType.CriarAposta)]
    public void Retorno_acima_de_50000_e_barrado_dizendo_o_valor_maximo(BetType tipo)
    {
        var ev = Frouxo();
        var d = ev.Avaliar(Ctx(tipo, 200m, 300m)); // retorno 60000
        d.Resultado.Should().Be(RiskOutcome.Recusar);
        d.Motivo.Should().Contain("teto de pagamento").And.Contain("aposte no máximo 166.66");
        ev.ValorMaximoNoTeto(300m).Should().Be(166.66m);
        ev.Avaliar(Ctx(tipo, 166.66m, 300m)).Resultado.Should().NotBe(RiskOutcome.Recusar);
    }

}
