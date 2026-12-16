using System.Text.Json;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.OddsApiIo;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Correcoes do feed real pre-jogo (diagnostico de 16/12/2026). Fixtures = recortes REAIS do /odds/multi com
// includeOrderBook=true (Ajax x Getafe 74173384, Frosinone x Lazio 71945492), orderBook reduzido ao marketMatched.
public sealed class FeedRealPreJogoTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 16, 17, 40, 0, TimeSpan.Zero);
    private static readonly LigaResolvida Liga = new("x", "soccer_epl", "Liga", "Pais", "liga");

    private static OiEventoOdds Evento(string json) => JsonSerializer.Deserialize<OiEventoOdds>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static LoteOddsApiIo Montar(string json, Action<OddsApiIoOpcoes>? ajuste = null)
    {
        var o = new OddsApiIoOpcoes { ApiKey = "x" };
        ajuste?.Invoke(o);
        var ctx = new ContextoMapeamento(Agora, o, o.Referencia.Niveis(), new HashSet<string>(), new Precificador(Options.Create(new PrecificacaoOpcoes())));
        return OddsApiIoMapeador.MontarLote([(Evento(json), Liga)], ctx);
    }

    // Bet365 com updatedAt de horas (ultima MUDANCA de preco, nao confirmacao): no corte antigo de 60 min, sumia.
    private const string Frosinone = """
    {"id":71945492,"home":"Frosinone Calcio","away":"Lazio Rome","date":"2026-12-18T17:30:00Z","status":"pending",
     "league":{"name":"Italy - Serie A","slug":"italy-serie-a"},
     "bookmakers":{
      "Bet365":[
        {"name":"ML","updatedAt":"2026-12-16T11:08:13.367Z","odds":[{"home":"2.900","draw":"4.000","away":"2.150"}]},
        {"name":"Totals","updatedAt":"2026-12-16T16:33:57.13Z","odds":[{"hdp":2.5,"over":"1.350","under":"3.100"}]}],
      "Betfair Exchange":[
        {"name":"ML","updatedAt":"2026-12-16T16:41:10.658Z","odds":[{"home":"3.05","draw":"4.10","away":"2.28","layHome":"3.10","layAway":"2.32","layDraw":"4.20",
          "depthHome":"349.73","depthAway":"109.55","depthDraw":"285.98","depthLayHome":"676.1","depthLayAway":"396.51","depthLayDraw":"856.14",
          "orderBook":{"marketMatched":16691.82}}]},
        {"name":"Totals","updatedAt":"2026-12-16T17:36:20.38Z","odds":[{"hdp":2.5,"over":"1.39","under":"3.40","layOver":"1.42","layUnder":"3.60",
          "depthOver":"220.05","depthUnder":"2.72","depthLayOver":"6.52","depthLayUnder":"367.34","orderBook":{"marketMatched":47.4}}]}]}}
    """;

    private const string Ajax = """
    {"id":74173384,"home":"Ajax Amsterdam","away":"Getafe CF","date":"2026-12-17T20:00:00Z","status":"pending",
     "league":{"name":"UEFA Conference League","slug":"international-clubs-uefa-conference-league"},
     "bookmakers":{
      "Bet365":[
        {"name":"ML","updatedAt":"2026-12-16T15:56:36.291Z","odds":[{"home":"1.444","draw":"5.000","away":"6.000"}]},
        {"name":"Totals","updatedAt":"2026-12-16T14:07:36.284Z","odds":[{"hdp":2.5,"over":"1.525","under":"2.425"}]}],
      "Betfair Exchange":[
        {"name":"ML","updatedAt":"2026-12-16T17:32:58.346Z","odds":[{"home":"1.49","draw":"5.20","away":"6.80","layHome":"1.50","layAway":"7.40","layDraw":"5.40",
          "depthHome":"757.22","depthAway":"161.06","depthDraw":"63.66","depthLayHome":"410.46","depthLayAway":"45.39","depthLayDraw":"80.73",
          "orderBook":{"marketMatched":15766.99}}]},
        {"name":"Totals","updatedAt":"2026-12-16T17:35:30.332Z","odds":[
          {"hdp":2.5,"over":"1.58","under":"2.62","layOver":"1.62","layUnder":"2.74","depthOver":"14.47","depthUnder":"52.26","depthLayOver":"169.08","depthLayUnder":"10.6","orderBook":{"marketMatched":209.15}},
          {"hdp":3,"over":"1.91","under":"2.02","layOver":"1.98","layUnder":"2.10","depthOver":"100","depthUnder":"100","depthLayOver":"100","depthLayUnder":"100","orderBook":{"marketMatched":1176.71}}]}]}}
    """;

    private static string Fonte(LoteOddsApiIo r, string tipo) => r.Ancoras.Single(a => a.Tipo == tipo).Fonte;

    // b2: com includeOrderBook o Betfair traz marketMatched; ancora sharp quando o volume (>= GBP 500) E o spread passam.
    [Fact]
    public void Ml_e_totais_com_volume_casado_passam_o_gate_quando_o_spread_tambem_passa()
    {
        var fro = Montar(Frosinone);
        Fonte(fro, "1x2").Should().Be("exchange(Betfair Exchange)", "GBP 16.692 casados e spread <= 5% nas 3 selecoes");
        fro.Ancoras.Single(a => a.Tipo == "1x2").Tier.Should().Be(TierAncora.Sharp);
        // A linha 2.5 so tem GBP 47 casados (iliquida): com o 1x2 sharp, o total .5 vai para o modelo (nao para a Bet365).
        Fonte(fro, "total_gols_2.5").Should().Be("exchange(Betfair Exchange) via modelo de gols");

        var ajax = Montar(Ajax, o => o.LinhasTotaisPreJogo = "2.5,3");
        Fonte(ajax, "1x2").Should().Be("varejo(Bet365)", "GBP 15.767 casados, mas o fora tem spread 6.80/7.40 (8,8%)");
        Fonte(ajax, "total_gols_3.0").Should().Be("exchange(Betfair Exchange)", "GBP 1.177 casados e spread ~4%");
        Fonte(ajax, "total_gols_2.5").Should().Be("varejo(Bet365)", "GBP 209 < 500");
    }

    // b1 no feed real: Bet365 com 6h de idade no ML do Frosinone e 3,5h no total do Ajax continua valendo.
    [Fact]
    public void Bet365_com_horas_de_idade_continua_cotando_os_mercados_base()
    {
        var ajax = Montar(Ajax);
        ajax.Lote.Mercados.Select(m => m.Tipo).Should().Contain(["1x2", "dupla_chance", "empate_anula", "total_gols_2.5"]);
        var antigo = Montar(Ajax, o => o.MaxIdadeOddPreJogoMinutos = 60);
        antigo.Ancoras.Where(a => a.Tipo == "1x2").Should().BeEmpty("com o corte antigo de 60 min o 1x2 sumia (Bet365 velho, Betfair com spread largo)");
    }

    // ---------- b4: mercado que parou de vir sai do book ----------

    // Lote de um jogo com os mercados dados (tipo -> 2 selecoes).
    private static LoteOdds LoteJogo(string jogo, params string[] tipos)
    {
        var f = new FixtureId(jogo);
        var mercados = tipos.Select(t => new Market(new MarketId($"{jogo}:{t}"), f, t, t, PriceState.Open)).ToList();
        var selecoes = mercados.SelectMany(m => new[] { new Selection(new SelectionId($"{m.Id.Value}:a"), m.Id, "A"), new Selection(new SelectionId($"{m.Id.Value}:b"), m.Id, "B") }).ToList();
        var precos = selecoes.Select(x => new Price(x.Id, 1.90m, PriceState.Open, 1, Agora)).ToList();
        return new LoteOdds([new Fixture(f, "x", "A", "B", Agora.AddDays(1), FixtureStatus.Scheduled)], mercados, selecoes, precos);
    }

    private static List<string> Tipos(PriceBook book, string jogo) => book.ObterJogo(new FixtureId(jogo))!.Mercados.Select(m => m.Mercado.Tipo).ToList();

    private static LoteOdds Juntar(params LoteOdds[] lotes) => new(lotes.SelectMany(l => l.Jogos).ToList(), lotes.SelectMany(l => l.Mercados).ToList(),
        lotes.SelectMany(l => l.Selecoes).ToList(), lotes.SelectMany(l => l.Precos).ToList());

    [Fact]
    public void Mercado_que_some_do_lote_de_um_jogo_presente_sai_do_book_e_jogo_ausente_mantem()
    {
        var book = new PriceBook(new RelogioFixo(Agora));
        book.Reconciliar(Juntar(LoteJogo("j1", "1x2", "escanteios_total_9.5", "total_gols_2.5"), LoteJogo("j2", "1x2", "ambas_marcam")), Agora);

        // Proximo ciclo: j1 sem escanteios; j2 fora do lote (ex.: orcamento esgotado).
        book.Reconciliar(LoteJogo("j1", "1x2", "total_gols_2.5"), Agora.AddMinutes(5));

        Tipos(book, "j1").Should().BeEquivalentTo(["1x2", "total_gols_2.5"]);
        book.ObterPreco(new SelectionId("j1:escanteios_total_9.5:a")).Should().BeNull("o preco velho nao fica no book");
        Tipos(book, "j2").Should().BeEquivalentTo(["1x2", "ambas_marcam"], "jogo ausente do lote nao e tocado");
    }

    [Fact]
    public void Atualizar_so_inclui_e_o_atualizador_reconcilia_so_com_lote_completo_por_jogo()
    {
        var antigo = new PriceBook(new RelogioFixo(Agora));
        antigo.Atualizar(LoteJogo("j1", "1x2", "escanteios_total_9.5"), Agora);
        antigo.Atualizar(LoteJogo("j1", "1x2"), Agora);
        Tipos(antigo, "j1").Should().Contain("escanteios_total_9.5", "Atualizar (fontes sem retrato completo) segue so incluindo");

        var book = new PriceBook(new RelogioFixo(Agora));
        var fonte = new FonteFixa { LoteCompletoPorJogo = true, Lote = LoteJogo("j1", "1x2", "escanteios_total_9.5") };
        var atualizador = new AtualizadorPrecos(fonte, book, new RelogioFixo(Agora));
        atualizador.AtualizarPrecosAsync().GetAwaiter().GetResult();
        fonte.Lote = LoteJogo("j1", "1x2");
        atualizador.AtualizarPrecosAsync().GetAwaiter().GetResult();
        Tipos(book, "j1").Should().Equal("1x2");
    }

    // ---------- c: ordem canonica ----------

    [Fact]
    public void O_1x2_lidera_mesmo_entrando_depois_dos_exoticos()
    {
        var book = new PriceBook(new RelogioFixo(Agora));
        // 1o ciclo: so exoticos/modelo (o 1x2 ainda nao tinha preco); depois o 1x2 e os base chegam.
        book.Atualizar(LoteJogo("j1", "intervalo_final", "escanteios_total_9.5", "placar_exato", "primeiro_tempo_1x2", "cartoes_total_4.5"), Agora);
        book.Atualizar(LoteJogo("j1", "handicap_-0.5", "total_gols_2.5", "ambas_marcam", "empate_anula", "dupla_chance", "1x2", "total_gols_1.5"), Agora);

        Tipos(book, "j1").Should().Equal(
            "1x2", "dupla_chance", "empate_anula", "ambas_marcam", "total_gols_2.5", "total_gols_1.5", "handicap_-0.5", // base
            "placar_exato",                                                                                         // modelo
            "primeiro_tempo_1x2", "intervalo_final", "escanteios_total_9.5", "cartoes_total_4.5");                  // exoticos
        book.Listar().Single().Mercados[0].Mercado.Tipo.Should().Be("1x2");
    }

    // ---------- a: observabilidade do modelo ----------

    [Fact]
    public void Status_do_modelo_por_evento_calibrou_ou_o_motivo()
    {
        var ok = Montar(Frosinone).Modelo!.Single();
        (ok.Calibrou, ok.Tier, ok.Motivo).Should().Be((true, TierAncora.Sharp, (string?)null));
        ok.Mercados.Should().BeGreaterThan(10).And.Be(Montar(Frosinone).Ancoras.Count(a => a.DoModelo));

        var semTotal = Montar(Ajax.Replace("\"name\":\"Totals\"", "\"name\":\"Outro\"")).Modelo!.Single();
        (semTotal.Calibrou, semTotal.Mercados, semTotal.Motivo).Should().Be((false, 0, StatusModeloJogo.SemLinhaMeia));

        var semMl = Montar(Ajax.Replace("\"name\":\"ML\"", "\"name\":\"Outro\"")).Modelo!.Single();
        semMl.Motivo.Should().Be(StatusModeloJogo.SemUmXDois);

        var c = new CoberturaModeloOddsApiIo().Registrar([ok, semTotal, semMl], Agora);
        c.Should().Be(new DuplaChance.Shared.Contracts.CoberturaModeloGols(3, 1, 1, 1, Agora));
    }

    [Fact]
    public void Relatorio_de_precificacao_traz_a_contagem_de_jogos_com_modelo()
    {
        using var banco = new OrquestradorDbTeste();
        var cobertura = new CoberturaModeloOddsApiIo();
        new DuplaChance.Orquestrador.RelatorioPrecificacao(banco.NovoContexto(), cobertura).Gerar(Agora.AddDays(-1), Agora).Modelo.Should().BeNull();
        cobertura.Registrar([Montar(Frosinone).Modelo!.Single()], Agora);
        var r = new DuplaChance.Orquestrador.RelatorioPrecificacao(banco.NovoContexto(), cobertura).Gerar(Agora.AddDays(-1), Agora);
        (r.Modelo!.JogosFutebolPreJogo, r.Modelo.ComModelo).Should().Be((1, 1));
    }

    private sealed class FonteFixa : IOddsFeedSource
    {
        public LoteOdds Lote { get; set; } = new([], [], [], []);
        public bool LoteCompletoPorJogo { get; init; }
        public string Nome => "fixa";
        public Task<LoteOdds> BuscarAsync(CancellationToken ct = default) => Task.FromResult(Lote);
    }
}
