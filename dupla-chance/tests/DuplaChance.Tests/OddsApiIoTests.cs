using System.Net;
using System.Text.Json;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.OddsApiIo;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace DuplaChance.Tests;

// Fonte odds-api.io v3: mapeador (payloads no formato da doc, DC/BTTS nativos, esportes sem empate),
// hierarquia da referencia sem vig, /odds/multi em lotes de 10, backoff/rate limit, casa down / odd velha,
// troca de fonte por config. Nenhum teste chama a rede.
public sealed class OddsApiIoTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private const string Chave = "chave-oddsapiio-de-teste";
    private const string Recente = "2026-12-15T11:55:00Z";
    private const string Velha = "2026-12-15T09:00:00Z";

    private readonly ITestOutputHelper _saida;
    public OddsApiIoTests(ITestOutputHelper saida) => _saida = saida;

    // Futebol no formato de /odds da doc: Bet365 (ML, Double Chance, BTTS, Totals) e Betfair Exchange
    // (ML, BTTS e Totals 2.5 com back/lay e volume casado acima do gate de liquidez; SEM Double Chance).
    private static string Futebol(string atualizadoBet365 = Recente, string atualizadoBetfair = Recente, string layHome = "2.22") => $$"""
    {
      "id": 61300001, "home": "Arsenal", "away": "Chelsea", "date": "2026-12-16T20:00:00Z", "status": "pending",
      "sport": {"name": "Football", "slug": "football"},
      "league": {"name": "England - Premier League", "slug": "england-premier-league"},
      "bookmakers": {
        "Bet365": [
          {"name": "ML", "updatedAt": "{{atualizadoBet365}}", "odds": [{"home": "2.10", "draw": "3.40", "away": "3.50"}]},
          {"name": "Double Chance", "updatedAt": "{{atualizadoBet365}}", "odds": [{"home": "1.30", "draw": "1.36", "away": "1.72"}]},
          {"name": "Both Teams To Score", "updatedAt": "{{atualizadoBet365}}", "odds": [{"yes": "1.80", "no": "1.95"}]},
          {"name": "Totals", "updatedAt": "{{atualizadoBet365}}", "odds": [
            {"hdp": 1.5, "over": "1.30", "under": "3.40"},
            {"hdp": 2.5, "over": "1.95", "under": "1.85"},
            {"hdp": 3.5, "over": "3.10", "under": "1.36"}]}
        ],
        "Betfair Exchange": [
          {"name": "ML", "updatedAt": "{{atualizadoBetfair}}", "odds": [
            {"orderBook": {"marketMatched": 184000}, "home": "2.20", "layHome": "{{layHome}}", "draw": "3.55", "layDraw": "3.60", "away": "3.70", "layAway": "3.75"}]},
          {"name": "Both Teams To Score", "updatedAt": "{{atualizadoBetfair}}", "odds": [
            {"orderBook": {"marketMatched": 2400}, "yes": "1.86", "layYes": "1.88", "no": "2.12", "layNo": "2.16"}]},
          {"name": "Totals", "updatedAt": "{{atualizadoBetfair}}", "odds": [
            {"orderBook": {"marketMatched": 31000}, "hdp": 2.5, "over": "2.02", "layOver": "2.04", "under": "1.96", "layUnder": "1.98"}]}
        ]
      }
    }
    """;

    private static readonly LigaResolvida Epl = new("england-premier-league", "soccer_epl", "Premier League", "Inglaterra", "premier-league");
    private static readonly LigaResolvida Nba = new("usa-nba", "basketball_nba", "NBA", null, "nba");
    private static readonly LigaResolvida Atp = new("atp-australian-open", "tennis_atp_australian_open", "Australian Open", null, null);

    private static OiEventoOdds Evento(string json) => JsonSerializer.Deserialize<OiEventoOdds>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static ContextoMapeamento Ctx(Action<OddsApiIoOpcoes>? ajuste = null, params string[] invalidas)
    {
        var o = new OddsApiIoOpcoes { ApiKey = Chave };
        ajuste?.Invoke(o);
        return new ContextoMapeamento(Agora, o, o.Referencia.Niveis(), new HashSet<string>(invalidas, StringComparer.OrdinalIgnoreCase), NovoPrecificador());
    }

    // Skew favorito-azarao DESLIGADO por padrao nestes testes: eles conferem a hierarquia/tier (margem de tier
    // plana). O skew tem testes proprios (PrecificacaoFielTests) e um ponta-a-ponta aqui com o default.
    private static Precificador NovoPrecificador(Action<PrecificacaoOpcoes>? ajuste = null)
    {
        var p = new PrecificacaoOpcoes { CoefSkewFavoritoAzarao = 0m };
        ajuste?.Invoke(p);
        return new Precificador(Options.Create(p));
    }

    // Referencia do exchange sem profundidade: meio back/lay em PROBABILIDADE, normalizacao simples (sem Shin).
    private static IReadOnlyList<decimal> MeioExchange(params (decimal Back, decimal Lay)[] sel)
        => Devig.Normalizar(sel.Select(x => (1m / x.Back + 1m / x.Lay) / 2m).ToList(), MetodoDevig.Proporcional, 1m);

    private static decimal Odd(LoteOdds l, string selecao) => l.Precos.Single(p => p.SelectionId.Value == selecao).Odd;

    // ---------- mapeador ----------

    [Fact]
    public void Futebol_da_doc_vira_1x2_dupla_chance_DERIVADA_ambas_marcam_e_totais_por_linha()
    {
        var r = OddsApiIoMapeador.MontarLote([(Evento(Futebol()), Epl)], Ctx(o => o.MercadosModelo = false));
        var l = r.Lote;

        var jogo = l.Jogos.Should().ContainSingle().Subject;
        jogo.Id.Value.Should().Be("oi-61300001");
        jogo.CompetitionId.Should().Be("odds-api-io:soccer_epl");
        jogo.Liga.Should().Be("Premier League");
        jogo.Pais.Should().Be("Inglaterra");
        jogo.MandanteLogoUrl.Should().NotBeNull();
        Esportes.DoJogo(jogo).Should().Be(Esportes.Futebol);

        l.Mercados.Select(m => m.Tipo).Should().BeEquivalentTo(
            "1x2", "dupla_chance", "empate_anula", "ambas_marcam", "total_gols_1.5", "total_gols_2.5", "total_gols_3.5");
        l.Selecoes.Where(s => s.MarketId.Value == "oi-61300001:dupla_chance").Select(s => s.Id.Value)
            .Should().Equal("oi-61300001:dupla_chance:1x", "oi-61300001:dupla_chance:12", "oi-61300001:dupla_chance:x2");

        // 1x2 ancorado no Betfair (meio back/lay, normalizacao simples) = tier sharp, margem 6%.
        var ml = MeioExchange((2.20m, 2.22m), (3.55m, 3.60m), (3.70m, 3.75m));
        Odd(l, "oi-61300001:1x2:casa").Should().Be(Precificador.OddComMargem(ml[0], 0.08m));

        // Dupla chance DERIVADA do 1x2 justo mesmo com a nativa da Bet365 presente (que fica so como sanity-check).
        Odd(l, "oi-61300001:dupla_chance:1x").Should().Be(Precificador.OddComMargem(ml[0] + ml[1], 0.08m));
        Odd(l, "oi-61300001:dupla_chance:x2").Should().Be(Precificador.OddComMargem(ml[1] + ml[2], 0.08m));

        r.Ancoras.ToDictionary(a => a.Tipo, a => a.Fonte).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["1x2"] = "exchange(Betfair Exchange)",
            ["dupla_chance"] = "exchange(Betfair Exchange) derivada do 1x2",
            ["empate_anula"] = "exchange(Betfair Exchange) derivada do 1x2",
            ["ambas_marcam"] = "exchange(Betfair Exchange)",
            ["total_gols_1.5"] = "varejo(Bet365)",
            ["total_gols_2.5"] = "exchange(Betfair Exchange)",
            ["total_gols_3.5"] = "varejo(Bet365)",
        });

        foreach (var a in r.Ancoras)
            _saida.WriteLine($"{a.Mercado.Value} -> {a.Fonte}: " + string.Join("  ",
                l.Selecoes.Where(s => s.MarketId == a.Mercado).Select(s => $"{s.Rotulo}={Odd(l, s.Id.Value):0.00}")));
    }

    // Payload real de hoje: nenhuma casa precifica Double Chance (Bet365 0/10, Betfair 0/10).
    private static string FutebolSemDC(string atualizadoBetfair = Recente)
        => string.Join("\n", Futebol(atualizadoBetfair: atualizadoBetfair).Split('\n').Where(linha => !linha.Contains("\"Double Chance\"")));

    [Fact]
    public void Sem_DC_nativa_a_Dupla_chance_sai_derivada_do_1x2_JUSTO_com_a_margem_do_1x2()
    {
        FutebolSemDC().Should().NotContain("Double Chance");
        var r = OddsApiIoMapeador.MontarLote([(Evento(FutebolSemDC()), Epl)], Ctx());
        var l = r.Lote;

        l.Mercados.Select(m => m.Tipo).Should().Contain("dupla_chance");
        l.Selecoes.Where(s => s.MarketId.Value == "oi-61300001:dupla_chance").Select(s => (s.Id.Value, s.Rotulo)).Should().Equal(
            ("oi-61300001:dupla_chance:1x", "Arsenal ou empate"), ("oi-61300001:dupla_chance:12", "Arsenal ou Chelsea"),
            ("oi-61300001:dupla_chance:x2", "Empate ou Chelsea"));

        // Probabilidades justas do 1x2 (ancorado no Betfair liquido = sharp): 1X = casa+empate, 12 = casa+fora,
        // X2 = empate+fora; margem da DC = a do 1x2 sharp (6%), base soma-2.
        var ml = MeioExchange((2.20m, 2.22m), (3.55m, 3.60m), (3.70m, 3.75m));
        Odd(l, "oi-61300001:dupla_chance:1x").Should().Be(Precificador.OddComMargem(ml[0] + ml[1], 0.08m));
        Odd(l, "oi-61300001:dupla_chance:12").Should().Be(Precificador.OddComMargem(ml[0] + ml[2], 0.08m));
        Odd(l, "oi-61300001:dupla_chance:x2").Should().Be(Precificador.OddComMargem(ml[1] + ml[2], 0.08m));

        // Nao e a derivada da odd OFERTADA do 1x2 (que ja tem margem): essa pagaria menos.
        var ofertada = (string op) => Odd(l, $"oi-61300001:1x2:{op}");
        var daOfertada = Math.Round(1m / (1m / ofertada("empate") + 1m / ofertada("fora")), 2, MidpointRounding.ToZero);
        Odd(l, "oi-61300001:dupla_chance:x2").Should().BeGreaterThan(daOfertada);

        var a = r.Ancoras.Single(x => x.Tipo == "dupla_chance");
        a.DerivadaDe1x2.Should().BeTrue();
        a.Fonte.Should().Be("exchange(Betfair Exchange) derivada do 1x2");
        a.Tier.Should().Be(TierAncora.Sharp);
        a.Margem.Should().Be(0.08m);
    }

    [Fact]
    public void DC_derivada_segue_o_tier_do_1x2_varejo_e_respeita_a_odd_minima()
    {
        // So Bet365 (varejo), favorito pesado: 1X justo ~0.97 -> 1/(0.97 x 1.10) < 1.01 -> 1.01.
        const string json = """
        {"id": 5, "home": "City", "away": "Luton", "date": "2026-12-16T20:00:00Z", "status": "pending",
         "league": {"name": "England - Premier League", "slug": "england-premier-league"},
         "bookmakers": {"Bet365": [
           {"name": "ML", "updatedAt": "2026-12-15T11:55:00Z", "odds": [{"home": "1.10", "draw": "9.00", "away": "21.00"}]}]}}
        """;
        var r = OddsApiIoMapeador.MontarLote([(Evento(json), Epl)], Ctx());
        var ml = ReferenciaSemVig.DeVig([1.10m, 9.00m, 21.00m]);

        Odd(r.Lote, "oi-5:dupla_chance:1x").Should().Be(1.01m);
        Odd(r.Lote, "oi-5:dupla_chance:x2").Should().Be(Precificador.OddComMargem(ml[1] + ml[2], 0.10m));
        var a = r.Ancoras.Single(x => x.Tipo == "dupla_chance");
        (a.Fonte, a.Tier, a.Margem).Should().Be(("varejo(Bet365) derivada do 1x2", TierAncora.Varejo, 0.10m));
    }

    [Fact]
    public void Com_DC_nativa_a_publicada_continua_derivada_e_a_nativa_vira_sanity_check()
    {
        var r = OddsApiIoMapeador.MontarLote([(Evento(Futebol()), Epl)], Ctx());
        var nativa = ReferenciaSemVig.DeVig([1.30m, 1.36m, 1.72m], 2m);
        var ml = MeioExchange((2.20m, 2.22m), (3.55m, 3.60m), (3.70m, 3.75m));
        var dc = new[] { ml[0] + ml[1], ml[0] + ml[2], ml[1] + ml[2] };

        r.Lote.Mercados.Count(m => m.Tipo == "dupla_chance").Should().Be(1);
        Odd(r.Lote, "oi-61300001:dupla_chance:x2").Should().Be(Precificador.OddComMargem(dc[2], 0.08m))
            .And.NotBe(Precificador.OddComMargem(nativa[2], 0.10m));
        var a = r.Ancoras.Single(x => x.Tipo == "dupla_chance");
        a.DerivadaDe1x2.Should().BeTrue();
        a.DesvioNativa.Should().Be(Enumerable.Range(0, 3).Max(i => Math.Abs(dc[i] - nativa[i])));
    }

    // b3: sem 1x2 valido, mas com DC nativa, o 1x2 sai da DC pela identidade (casa = 1 - X2, empate = 1X + X2 - 1,
    // fora = 1 - 1X), como VAREJO; 1x2 + DC (+ empate anula) saem juntos. A DC nunca sai sozinha.
    [Fact]
    public void Sem_1x2_o_1x2_e_reconstruido_da_DC_nativa_como_varejo_e_a_DC_nunca_sai_sozinha()
    {
        var semMl = Futebol().Replace("\"name\": \"ML\"", "\"name\": \"Outro\"");
        var r = OddsApiIoMapeador.MontarLote([(Evento(semMl), Epl)], Ctx());
        var dc = ReferenciaSemVig.DeVig([1.30m, 1.36m, 1.72m], 2m); // [1X, 12, X2]

        decimal J(string sel) => r.Lote.Precos.Single(p => p.SelectionId.Value == $"oi-61300001:{sel}").ProbabilidadeJusta!.Value;
        J("1x2:casa").Should().BeApproximately(1m - dc[2], 0.000002m);
        J("1x2:empate").Should().BeApproximately(dc[0] + dc[2] - 1m, 0.000002m);
        J("1x2:fora").Should().BeApproximately(1m - dc[0], 0.000002m);
        (J("1x2:casa") + J("1x2:empate") + J("1x2:fora")).Should().BeApproximately(1m, 0.000002m);
        // A DC publicada (derivada do 1x2 reconstruido) e a nativa: a identidade fecha nos dois sentidos.
        J("dupla_chance:1x").Should().BeApproximately(dc[0], 0.000002m);
        J("dupla_chance:12").Should().BeApproximately(dc[1], 0.000002m);
        J("dupla_chance:x2").Should().BeApproximately(dc[2], 0.000002m);

        var a1x2 = r.Ancoras.Single(x => x.Tipo == "1x2");
        a1x2.Tier.Should().Be(TierAncora.Varejo);
        a1x2.ReconstruidoDaDc.Should().BeTrue();
        a1x2.Fonte.Should().EndWith("reconstruido da dupla chance");
        r.Ancoras.Single(x => x.Tipo == "dupla_chance").Tier.Should().Be(TierAncora.Varejo);
        r.Lote.Mercados.Select(m => m.Tipo).Should().Contain(["1x2", "dupla_chance", "empate_anula"]);
        // Modelo calibrado nele herda varejo.
        r.Ancoras.Where(x => x.DoModelo).Should().NotBeEmpty().And.OnlyContain(x => x.Tier == TierAncora.Varejo);
    }

    [Fact]
    public void DC_nativa_incoerente_sem_1x2_nem_1x2_nem_DC_saem()
    {
        // 1X 2.50 / 12 1.05 / X2 2.50: de-vigada, empate = 1X + X2 - 1 < 0 -> nada.
        var ruim = Futebol().Replace("\"name\": \"ML\"", "\"name\": \"Outro\"")
            .Replace("{\"home\": \"1.30\", \"draw\": \"1.36\", \"away\": \"1.72\"}", "{\"home\": \"2.50\", \"draw\": \"1.05\", \"away\": \"2.50\"}");
        var r = OddsApiIoMapeador.MontarLote([(Evento(ruim), Epl)], Ctx());
        r.Lote.Mercados.Should().NotContain(m => m.Tipo == "dupla_chance" || m.Tipo == "1x2");
    }

    [Fact]
    public void Identidade_1x2_DC_fecha_nos_dois_sentidos()
    {
        var x = new Referencia(NivelReferencia.Unica, ["Bet365"], [0.47m, 0.27m, 0.26m], null);
        var volta = OddsApiIoMapeador.UmXDoisDaDuplaChance(OddsApiIoMapeador.DuplaChanceDe1x2(x))!;
        volta.Probabilidades.Should().Equal(0.47m, 0.27m, 0.26m);
        volta.Tier.Should().Be(TierAncora.Varejo);
    }

    [Fact]
    public void Sem_1x2_nem_DC_nativa_a_Dupla_chance_fica_de_fora()
    {
        var semMl = FutebolSemDC().Replace("\"name\": \"ML\"", "\"name\": \"Outro\"");
        var r = OddsApiIoMapeador.MontarLote([(Evento(semMl), Epl)], Ctx());
        r.Lote.Mercados.Should().NotContain(m => m.Tipo == "dupla_chance" || m.Tipo == "1x2");
    }

    // DC derivada do 1x2 do exchange (o que a The Odds API faria), so para provar que nao e o que sai aqui.
    private static decimal TheOddsApi_DCDerivadaDoExchange()
        => DuplaChance.Ingestao.TheOddsApi.TheOddsApiMapeador.DuplaChance(2.21m, 3.575m, 3.725m).X2;

    [Fact]
    public void Basquete_sem_empate_vira_vencedor_e_ML_com_draw_fica_de_fora()
    {
        const string json = """
        {"id": 7, "home": "Lakers", "away": "Celtics", "date": "2026-12-16T01:00:00Z", "status": "pending",
         "league": {"name": "USA - NBA", "slug": "usa-nba"},
         "bookmakers": {
           "Bet365": [
             {"name": "ML", "updatedAt": "2026-12-15T11:55:00Z", "odds": [{"home": "1.80", "away": "2.05"}]},
             {"name": "Totals", "updatedAt": "2026-12-15T11:55:00Z", "odds": [{"hdp": 220.5, "over": "1.90", "under": "1.90"}]},
             {"name": "Spread", "updatedAt": "2026-12-15T11:55:00Z", "odds": [{"hdp": -2.5, "home": "1.91", "away": "1.89"}]}],
           "Outra": [
             {"name": "ML", "updatedAt": "2026-12-15T11:55:00Z", "odds": [{"home": "1.85", "draw": "15.0", "away": "2.10"}]}]
         }}
        """;
        var r = OddsApiIoMapeador.MontarLote([(Evento(json), Nba)], Ctx());

        r.Lote.Mercados.Select(m => m.Tipo).Should().BeEquivalentTo("vencedor", "total_pontos_220.5", "handicap_-2.5");
        r.Lote.Selecoes.Where(s => s.MarketId.Value == "oi-7:vencedor").Select(s => s.Rotulo).Should().Equal("Lakers", "Celtics");
        // A casa com draw no ML de basquete e invalida: o Vencedor sai so da Bet365.
        r.Ancoras.Single(a => a.Tipo == "vencedor").Fonte.Should().Be("varejo(Bet365)");
        r.Lote.Selecoes.Where(s => s.MarketId.Value == "oi-7:handicap_-2.5").Select(s => s.Rotulo).Should().Equal("Lakers -2.5", "Celtics +2.5");
    }

    [Fact]
    public void Tenis_vira_vencedor_partida_total_e_handicap_de_games_sem_escudo()
    {
        const string json = """
        {"id": 9, "home": "Sinner J.", "away": "Alcaraz C.", "date": "2026-12-16T09:00:00Z", "status": "pending",
         "league": {"name": "ATP - Australian Open", "slug": "atp-australian-open"},
         "bookmakers": {"Bet365": [
           {"name": "ML", "updatedAt": "2026-12-15T11:55:00Z", "odds": [{"home": "1.70", "away": "2.20"}]},
           {"name": "Totals (Games)", "updatedAt": "2026-12-15T11:55:00Z", "odds": [{"hdp": 38.5, "over": "1.87", "under": "1.93"}]},
           {"name": "Spread (Games)", "updatedAt": "2026-12-15T11:55:00Z", "odds": [{"hdp": -2.5, "home": "1.95", "away": "1.85"}]}]}}
        """;
        var r = OddsApiIoMapeador.MontarLote([(Evento(json), Atp)], Ctx());

        var jogo = r.Lote.Jogos.Single();
        Esportes.DoJogo(jogo).Should().Be(Esportes.Tenis);
        jogo.MandanteLogoUrl.Should().BeNull();
        jogo.LigaLogoUrl.Should().BeNull();
        r.Lote.Mercados.Select(m => m.Tipo).Should().BeEquivalentTo("vencedor_partida", "total_games_38.5", "handicap_games_-2.5");
        r.Lote.Mercados.Should().NotContain(m => m.Tipo == "dupla_chance" || m.Tipo == "1x2");
    }

    // ---------- hierarquia ----------

    private static readonly ReferenciaOpcoes Ref = new();
    private static IReadOnlyList<NivelReferencia> Niveis => Ref.Niveis();

    [Fact]
    public void Hierarquia_ON_Sharp_presente_ancora_antes_de_tudo()
    {
        var r = ReferenciaSemVig.Escolher([
            new("Bet365", [1.90m, 1.90m]),
            new("Betfair Exchange", [2.00m, 1.98m], Lay: [2.02m, 2.00m]),
            new("ON Sharp", [1.95m, 1.95m])], Ref, Niveis)!;
        r.Nivel.Should().Be(NivelReferencia.Sharp);
        r.Probabilidades.Should().Equal(0.5m, 0.5m);
    }

    [Fact]
    public void Hierarquia_com_Betfair_liquido_usa_o_meio_back_lay_sem_vig()
    {
        var r = ReferenciaSemVig.Escolher([
            new("Bet365", [1.80m, 2.00m]),
            new("Betfair Exchange", [2.00m, 1.96m], Lay: [2.02m, 1.98m], Casado: 5000m)], Ref, Niveis)!;
        r.Nivel.Should().Be(NivelReferencia.Exchange);
        r.Probabilidades.Should().Equal(MeioExchange((2.00m, 2.02m), (1.96m, 1.98m)));
    }

    [Theory]
    [InlineData(false, "2.30")]  // sem lay (ExigirLayExchange): nao e mercado de dois lados
    [InlineData(true, "2.30")]   // spread 15% > 5%
    public void Hierarquia_sem_Betfair_liquido_cai_para_a_mediana_de_2_casas(bool comLay, string lay)
    {
        var l = decimal.Parse(lay, System.Globalization.CultureInfo.InvariantCulture);
        var r = ReferenciaSemVig.Escolher([
            new("Bet365", [1.80m, 2.00m]),
            new("Betano", [1.90m, 1.90m]),
            new("Betfair Exchange", [2.00m, 1.96m], Lay: comLay ? [l, l] : null)], Ref, Niveis)!;
        r.Nivel.Should().Be(NivelReferencia.Mediana);
        r.Casas.Should().BeEquivalentTo("Bet365", "Betano");
        var a = ReferenciaSemVig.DeVig([1.80m, 2.00m]);
        var b = ReferenciaSemVig.DeVig([1.90m, 1.90m]);
        r.Probabilidades[0].Should().BeApproximately((a[0] + b[0]) / 2, 0.0000001m);
        r.Probabilidades.Sum().Should().BeApproximately(1m, 0.0000001m);
    }

    [Fact]
    public void Hierarquia_mediana_de_3_casas_pega_a_do_meio()
    {
        var r = ReferenciaSemVig.Escolher([
            new("A", [1.50m, 2.60m]), new("B", [1.80m, 2.00m]), new("C", [2.40m, 1.55m])], Ref, Niveis)!;
        r.Nivel.Should().Be(NivelReferencia.Mediana);
        r.Probabilidades[0].Should().BeApproximately(ReferenciaSemVig.DeVig([1.80m, 2.00m])[0], 0.0000001m);
    }

    [Fact]
    public void Hierarquia_so_Bet365_e_o_fallback_de_uma_casa()
    {
        var r = ReferenciaSemVig.Escolher([new("Bet365", [1.80m, 2.00m])], Ref, Niveis)!;
        r.Nivel.Should().Be(NivelReferencia.Unica);
        r.Fonte.Should().Be("varejo(Bet365)");
        r.Probabilidades.Should().Equal(ReferenciaSemVig.DeVig([1.80m, 2.00m]));
    }

    [Fact]
    public void Hierarquia_e_parametrizavel_e_nivel_desligado_nao_ancora()
    {
        var so = new ReferenciaOpcoes { Hierarquia = ["mediana", "unica"] };
        ReferenciaSemVig.Escolher([
                new("Bet365", [1.80m, 2.00m]), new("Betfair Exchange", [2.00m, 1.96m], Lay: [2.02m, 1.98m])], so, so.Niveis())!
            .Nivel.Should().Be(NivelReferencia.Unica);

        var semUnica = new ReferenciaOpcoes { Hierarquia = ["sharp", "exchange", "mediana"] };
        ReferenciaSemVig.Escolher([new("Bet365", [1.80m, 2.00m])], semUnica, semUnica.Niveis()).Should().BeNull();

        var invalida = () => new ReferenciaOpcoes { Hierarquia = ["pinnacle"] }.Niveis();
        invalida.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Odd_com_margem_arredonda_a_favor_da_casa_e_respeita_o_minimo()
    {
        Precificador.OddComMargem(0.5m, 0.05m).Should().Be(1.90m);
        Precificador.OddComMargem(0.99m, 0.05m).Should().Be(1.01m);
    }

    // ---------- casa down / odd velha ----------

    // b1: no pre-jogo o updatedAt e a hora da ULTIMA MUDANCA de preco, nao uma confirmacao. Mercado estavel ha horas/dias
    // continua sendo o preco da casa: a presenca na resposta basta (sem teto por padrao).
    [Fact]
    public void Pre_jogo_mercado_com_updatedAt_de_horas_ou_dias_e_mantido()
    {
        var dias = Agora.AddDays(-9).ToString("O");
        var r = OddsApiIoMapeador.MontarLote([(Evento(Futebol(dias, dias)), Epl)], Ctx());
        r.Lote.Jogos.Should().ContainSingle();
        r.Ancoras.Select(a => a.Tipo).Should().Contain(["1x2", "ambas_marcam", "dupla_chance"]);
        r.Ancoras.Single(a => a.Tipo == "1x2").Fonte.Should().Be("exchange(Betfair Exchange)");
    }

    [Fact]
    public void Pre_jogo_com_teto_configurado_a_odd_velha_cai_para_a_proxima_fonte()
    {
        var r = OddsApiIoMapeador.MontarLote([(Evento(Futebol(atualizadoBetfair: Velha)), Epl)], Ctx(o => o.MaxIdadeOddPreJogoMinutos = 60));
        r.Ancoras.Single(a => a.Tipo == "1x2").Fonte.Should().Be("varejo(Bet365)");
        r.Ancoras.Single(a => a.Tipo == "ambas_marcam").Fonte.Should().Be("varejo(Bet365)");

        var nada = OddsApiIoMapeador.MontarLote([(Evento(Futebol(Velha, Velha)), Epl)], Ctx(o => o.MaxIdadeOddPreJogoMinutos = 60));
        nada.Lote.Jogos.Should().BeEmpty();
        nada.Lote.Precos.Should().BeEmpty();
    }

    [Fact]
    public void Ao_vivo_o_corte_curto_continua_descartando()
    {
        var o = new OddsApiIoOpcoes { ApiKey = Chave };
        var ctx = new ContextoMapeamento(Agora, o, o.Referencia.Niveis(), new HashSet<string>(), NovoPrecificador());
        OddsApiIoMapeador.Recente(Agora.AddSeconds(-60), ctx, aoVivo: true).Should().BeTrue();
        OddsApiIoMapeador.Recente(Agora.AddSeconds(-(o.MaxIdadeOddAoVivoSegundos + 1)), ctx, aoVivo: true).Should().BeFalse();
        OddsApiIoMapeador.Recente(null, ctx, aoVivo: true).Should().BeFalse();
        // Pre-jogo, sem teto: dias de idade (e ate sem updatedAt) valem.
        OddsApiIoMapeador.Recente(Agora.AddDays(-9), ctx).Should().BeTrue();
        OddsApiIoMapeador.Recente(null, ctx).Should().BeTrue();
    }

    [Fact]
    public void Casa_down_ou_degradada_nao_ancora()
    {
        var r = OddsApiIoMapeador.MontarLote([(Evento(Futebol()), Epl)], Ctx(null, "Betfair Exchange"));
        r.Ancoras.Should().OnlyContain(a => a.Fonte.StartsWith("varejo(Bet365)") && a.Tier == TierAncora.Varejo);

        var nada = OddsApiIoMapeador.MontarLote([(Evento(Futebol()), Epl)], Ctx(null, "Betfair Exchange", "Bet365"));
        nada.Lote.Mercados.Should().BeEmpty();
    }

    [Fact]
    public void Exchange_com_spread_largo_nao_e_liquido()
    {
        var r = OddsApiIoMapeador.MontarLote([(Evento(Futebol(layHome: "2.60")), Epl)], Ctx());
        r.Ancoras.Single(a => a.Tipo == "1x2").Fonte.Should().Be("varejo(Bet365)");
    }

    [Fact]
    public async Task Fonte_tira_as_casas_down_do_bookmakers()
    {
        var api = new ApiFalsa { CasasJson = """[{"name":"Bet365","active":true,"status":"ok"},{"name":"Betfair Exchange","active":true,"status":"down","reason":"stale"}]""" };
        var (fonte, _) = Fonte(api);

        var lote = await fonte.BuscarAsync();

        lote.Jogos.Should().ContainSingle();
        api.Logs.Mensagens.Should().Contain(m => m.Contains("down/degraded") && m.Contains("Betfair Exchange"));
        api.Logs.Mensagens.Should().Contain(m => m.Contains("varejo=") && !m.Contains("exchange="));
    }

    // ---------- /odds/multi em lotes, paginacao, cota ----------

    [Fact]
    public async Task Odds_multi_em_lotes_de_10_e_X_Missing_Event_Ids()
    {
        var api = new ApiFalsa { QuantosEventos = 23, Ausente = 61300005 };
        var (fonte, cliente) = Fonte(api);

        var lote = await fonte.BuscarAsync();

        var multi = api.Pedidos.Where(p => p.Rota == "/v3/odds/multi").ToList();
        multi.Should().HaveCount(3);
        multi.Select(p => Param(p.Query, "eventIds")!.Split(',').Length).Should().Equal(10, 10, 3);
        Param(multi[0].Query, "bookmakers").Should().Be("Bet365,Betfair Exchange");
        Param(multi[0].Query, "includeOrderBook").Should().Be("true", "b2: volume casado do Betfair para o gate de liquidez");
        Param(multi[0].Query, "markets").Should().Be("ML,Double Chance,Both Teams To Score,Totals,Spread,European Handicap,"
            + "Corners Totals,Corners Spread,Bookings Totals,Bookings Spread,ML HT,Totals HT,ML 2H,Totals 2H,Both Teams To Score HT,Half Time / Full Time", "cauda longa entra com LiquidacaoExterna (padrao)");
        lote.Jogos.Should().HaveCount(22, "o ausente (X-Missing-Event-Ids) nao volta");
        api.Logs.Mensagens.Should().Contain(m => m.Contains("1 ausentes"));
        api.Logs.Mensagens.Should().Contain(m => m.Contains("modelo de gols em "), "a: cobertura do modelo por ciclo")
            .And.Contain(m => m.Contains(") calibrou: ") || m.Contains(") nao calibrou: "), "a: status do modelo por evento");
        cliente.CotaAtual!.Restante.Should().Be(4900);
        cliente.CotaAtual.Limite.Should().Be(5000);
        // So o futebol: a liga de outro esporte/fora do catalogo nao gera /odds.
        api.Pedidos.Where(p => p.Rota == "/v3/events").Select(p => Param(p.Query, "status")).Should().OnlyContain(s => s == "pending");
    }

    [Fact]
    public async Task Cota_abaixo_da_reserva_para_a_rodada()
    {
        var api = new ApiFalsa { QuantosEventos = 23, Restante = 100 };
        var (fonte, _) = Fonte(api);

        var lote = await fonte.BuscarAsync();

        api.Pedidos.Count(p => p.Rota == "/v3/odds/multi").Should().Be(0);
        lote.Jogos.Should().BeEmpty();
        api.Logs.Mensagens.Should().Contain(m => m.Contains("abaixo da reserva"));
    }

    [Fact]
    public async Task Eventos_paginados_com_limit_e_skip()
    {
        // 5 eventos do catalogo + 1 de liga fora dele = 6: paginas 0-1, 2-3, 4-5 (cheia) e 6 (vazia, para).
        var api = new ApiFalsa { QuantosEventos = 5 };
        var (fonte, _) = Fonte(api, o => o.EventosPorPagina = 2);

        await fonte.BuscarAsync();

        api.Pedidos.Where(p => p.Rota == "/v3/events").Select(p => Param(p.Query, "skip")).Should().Equal("0", "2", "4", "6");
    }

    // ---------- rate limit / backoff ----------

    [Fact]
    public async Task Status_429_espera_o_Retry_After_e_tenta_de_novo()
    {
        var api = new ApiFalsa();
        api.Falhas.Enqueue((HttpStatusCode.TooManyRequests, 7));
        var (_, cliente) = Fonte(api);

        var ligas = await cliente.LigasAsync("football");

        ligas.Should().NotBeEmpty();
        api.Esperas.Should().Equal(TimeSpan.FromSeconds(7));
        api.Pedidos.Should().HaveCount(2);
    }

    [Fact]
    public async Task Status_5xx_backoff_exponencial_e_desiste_apos_MaxTentativas_sem_vazar_a_chave()
    {
        var api = new ApiFalsa();
        for (var i = 0; i < 3; i++) api.Falhas.Enqueue((HttpStatusCode.ServiceUnavailable, null));
        var (_, cliente) = Fonte(api);

        var acao = () => cliente.LigasAsync("football");

        var ex = (await acao.Should().ThrowAsync<OddsApiIoException>()).Which;
        ex.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
        ex.Message.Should().NotContain(Chave).And.NotContain("apiKey").And.Contain("/leagues");
        api.Esperas.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        api.Pedidos.Should().HaveCount(3);
    }

    [Fact]
    public async Task Status_401_nao_tenta_de_novo()
    {
        var api = new ApiFalsa();
        api.Falhas.Enqueue((HttpStatusCode.Unauthorized, null));
        var (_, cliente) = Fonte(api);

        await ((Func<Task>)(() => cliente.LigasAsync("football"))).Should().ThrowAsync<OddsApiIoException>();
        api.Pedidos.Should().HaveCount(1);
        api.Esperas.Should().BeEmpty();
    }

    [Fact]
    public async Task Bookmakers_nao_leva_a_chave_e_os_outros_levam_na_query()
    {
        var api = new ApiFalsa();
        var (fonte, _) = Fonte(api);
        await fonte.BuscarAsync();

        api.Pedidos.Single(p => p.Rota == "/v3/bookmakers").Query.Should().NotContain("apiKey");
        api.Pedidos.Where(p => p.Rota != "/v3/bookmakers").Should().OnlyContain(p => Param(p.Query, "apiKey") == Chave);
        api.Logs.Mensagens.Should().NotContain(m => m.Contains(Chave));
    }

    // ---------- logs da ancora ----------

    [Fact]
    public async Task Loga_a_fonte_que_ancorou_cada_mercado()
    {
        var api = new ApiFalsa();
        var (fonte, _) = Fonte(api);
        await fonte.BuscarAsync();

        var detalhe = api.Logs.Entradas.Where(e => e.Categoria == OddsApiIoFeedSource.LogAncoras).ToList();
        detalhe.Should().OnlyContain(e => e.Nivel == LogLevel.Debug);
        detalhe.Select(e => e.Mensagem).Should().Contain(m => m.StartsWith("odds-api.io: mercado oi-61300001:1x2 ancorado por exchange(Betfair Exchange), tier Sharp, margem 0.08"));
        detalhe.Select(e => e.Mensagem).Should().Contain(m => m.StartsWith("odds-api.io: mercado oi-61300001:dupla_chance ancorado por exchange(Betfair Exchange) derivada do 1x2, tier Sharp, margem 0.08"));
        detalhe.Select(e => e.Mensagem).Should().Contain(m => m.StartsWith("odds-api.io: mercado oi-61300001:placar_exato ancorado por exchange(Betfair Exchange) via modelo de gols, tier Sharp, margem 0.12"));
        api.Logs.Mensagens.Should().Contain(m => m.Contains("exchange=") && m.Contains("sharp > exchange > mediana > unica"));
    }

    // ---------- ligas ----------

    [Fact]
    public void Ligue_1_e_a_francesa_e_as_copas_resolvem_pelos_slugs_reais_do_catalogo()
    {
        // Nomes/slugs reais de GET /leagues?sport=football (2026-12-17), com os vizinhos que NAO podem casar.
        var r = LigasOddsApiIo.Resolver("football", [
            new("France - Ligue 1", "france-ligue-1", 90),
            new("England - League One", "england-league-one", 196),
            new("France - Ligue 2", "france-ligue-2", 90),
            new("Spain - Copa del Rey", "spain-copa-del-rey", 20),
            new("Spain - Supercopa", "spain-supercopa", 3),
            new("England - FA Cup", "england-fa-cup", 56),
            new("England Amateur - FA Cup, Women", "england-amateur-fa-cup-women", 16),
            new("England - EFL Cup", "england-efl-cup", 5),
            new("England - EFL Trophy, Knockout stage", "england-efl-trophy-knockout-stage", 8),
            new("Italy - Coppa Italia", "italy-coppa-italia", 9),
            new("Italy - Coppa Italia, Women", "italy-coppa-italia-women", 8),
            new("Italy - Super Cup", "italy-super-cup", 1),
            new("Germany - DFB Pokal", "germany-dfb-pokal", 4),
            new("Portugal - Taca de Portugal", "portugal-taca-de-portugal", 5),
            new("Portugal - Taca da Liga", "portugal-taca-da-liga", 2),
            new("France - Coupe de France", "france-coupe-de-france", 60),
            new("Brazil - Copa do Brasil", "brazil-copa-do-brasil", 20)]);

        r.PorSlug.ToDictionary(kv => kv.Key, kv => kv.Value.SportKey).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["france-ligue-1"] = "soccer_france_ligue_one",
            ["spain-copa-del-rey"] = "soccer_spain_copa_del_rey",
            ["spain-supercopa"] = "soccer_spain_supercopa",
            ["england-fa-cup"] = "soccer_fa_cup",
            ["england-efl-cup"] = "soccer_england_efl_cup",
            ["italy-coppa-italia"] = "soccer_italy_coppa_italia",
            ["italy-super-cup"] = "soccer_italy_supercoppa",
            ["germany-dfb-pokal"] = "soccer_germany_dfb_pokal",
            ["portugal-taca-de-portugal"] = "soccer_portugal_taca_de_portugal",
            ["france-coupe-de-france"] = "soccer_france_coupe_de_france",
            ["brazil-copa-do-brasil"] = "soccer_brazil_copa_brasil",
        });
        r.LigasIgnoradas.Should().BeEquivalentTo("england-league-one", "france-ligue-2", "england-amateur-fa-cup-women",
            "england-efl-trophy-knockout-stage", "italy-coppa-italia-women", "portugal-taca-da-liga");
        r.PorSlug["france-ligue-1"].Nome.Should().Be("Ligue 1");
        r.PorSlug["france-coupe-de-france"].Pais.Should().Be("França");
        r.PorSlug["italy-super-cup"].Nome.Should().Be("Supercoppa Italiana");
    }

    [Fact]
    public void Ligue_1_e_liga_principal_e_as_copas_nao()
    {
        var o = new DuplaChance.Ingestao.Vitrine.VitrineOpcoes();
        o.Posicao("soccer_france_ligue_one").Should().NotBeNull();
        foreach (var copa in new[] { "soccer_spain_copa_del_rey", "soccer_fa_cup", "soccer_england_efl_cup", "soccer_italy_coppa_italia",
                     "soccer_germany_dfb_pokal", "soccer_portugal_taca_de_portugal", "soccer_france_coupe_de_france",
                     "soccer_italy_supercoppa", "soccer_spain_supercopa" })
            o.Posicao(copa).Should().BeNull($"{copa}: copa so aparece em Todas as ligas, quando tem jogo com preco");
    }

    [Fact]
    public void Ligas_resolvem_pelo_slug_da_doc_pelo_nome_e_tenis_ATP()
    {
        var r = LigasOddsApiIo.Resolver("football", [
            new("England - Premier League", "england-premier-league", 10),
            new("Spain - LaLiga", "spain-laliga", 10),
            new("Italy - Serie A", "italy-serie-a-xyz", 10), // slug diferente, nome casa
            new("Japan - J1 League", "japan-j1-league", 10)]);
        r.PorSlug["england-premier-league"].SportKey.Should().Be("soccer_epl");
        r.PorSlug["spain-laliga"].SportKey.Should().Be("soccer_spain_la_liga");
        r.PorSlug["italy-serie-a-xyz"].SportKey.Should().Be("soccer_italy_serie_a");
        r.LigasIgnoradas.Should().Equal("japan-j1-league");
        r.CatalogoSemPar.Should().Contain("soccer_brazil_campeonato").And.NotContain("basketball_nba");

        var o = LigasOddsApiIo.Resolver("football", [new("Brasil", "brazil-x", 1)],
            new Dictionary<string, string> { ["brazil-x"] = "soccer_brazil_campeonato" });
        o.PorSlug["brazil-x"].Nome.Should().Be("Brasileirão Série A");

        var t = LigasOddsApiIo.Resolver("tennis", [
            new("ATP - Australian Open", "atp-australian-open", 5),
            new("ATP Challenger - Bangkok", "atp-challenger-bangkok", 5),
            new("WTA - Australian Open", "wta-australian-open", 5),
            new("ATP Doubles - Paris", "atp-doubles-paris", 5)]);
        t.PorSlug.Keys.Should().Equal("atp-australian-open");
        t.PorSlug["atp-australian-open"].SportKey.Should().Be("tennis_atp_australian_open");
        t.PorSlug["atp-australian-open"].Nome.Should().Be("Australian Open");
    }

    // ---------- diagnostico (ligas + cobertura real por mercado) ----------

    [Fact]
    public async Task Diagnostico_lista_ligas_casadas_sem_par_e_cobertura_real_por_casa_e_mercado()
    {
        var api = new ApiFalsa { QuantosEventos = 3 };
        var o = new OddsApiIoOpcoes { ApiKey = Chave };
        var d = new DiagnosticoOddsApiIo(new OddsApiIoClient(api, Options.Create(o), new RelogioFixo(Agora)), Options.Create(o), new RelogioFixo(Agora));

        var r = await d.ExecutarAsync(amostraPorEsporte: 2);

        var futebol = r.Ligas.Single(l => l.Sport == "football");
        futebol.Casadas.Should().ContainSingle(l => l.Slug == "england-premier-league" && l.SportKey == "soccer_epl"
                                                    && l.NomeOddsApiIo == "England - Premier League" && l.Eventos == 20);
        futebol.CatalogoSemPar.Should().Contain("soccer_brazil_campeonato");
        futebol.AmostraIgnoradas.Should().Equal("japan-j1-league (Japan - J1 League)");
        r.Ligas.Single(l => l.Sport == "basketball").CatalogoSemPar.Should().Equal("basketball_nba");
        r.Ligas.Should().Contain(l => l.Sport == "tennis", "diagnostico inclui o tenis mesmo com Feed:Tenis desligado");

        var cob = r.Cobertura.Where(c => c.Sport == "football").ToDictionary(c => c.Mercado);
        cob["ML"].EventosAmostra.Should().Be(2);
        cob["ML"].PrecificadoPorCasa.Should().Equal(new Dictionary<string, int> { ["Bet365"] = 2, ["Betfair Exchange"] = 2 });
        cob["ML"].BetfairLiquido.Should().Be(2);
        cob["Double Chance"].PrecificadoPorCasa["Betfair Exchange"].Should().Be(0, "o Betfair do payload nao traz Double Chance");
        cob["Double Chance"].PrecificadoPorCasa["Bet365"].Should().Be(2);
        cob["Spread"].PrecificadoPorCasa.Values.Should().OnlyContain(n => n == 0);
        cob["Totals"].BetfairLiquido.Should().Be(2);
        api.Pedidos.Count(p => p.Rota == "/v3/odds/multi").Should().Be(1);
        Param(api.Pedidos.Single(p => p.Rota == "/v3/odds/multi").Query, "eventIds")!.Split(',').Should().HaveCount(2);
        r.Requisicoes.Should().Be(api.Pedidos.Count);
    }

    [Fact]
    public void Diagnostico_sem_chave_nao_esta_disponivel()
    {
        var o = Options.Create(new OddsApiIoOpcoes());
        new DiagnosticoOddsApiIo(new OddsApiIoClient(new ApiFalsa(), o, new RelogioFixo(Agora)), o, new RelogioFixo(Agora))
            .Disponivel.Should().BeFalse();
    }

    // ---------- registro / troca por config ----------

    [Fact]
    public void Feed_Fonte_oddsapiio_registra_com_fallback_e_dormente_sem_chave()
    {
        var sp = Registrar(new() { ["Feed:Fonte"] = "oddsapiio" });
        sp.GetRequiredService<IOddsFeedSource>().Should().BeOfType<FonteOddsComFallback>().Which.Nome.Should().Be("odds-api-io");
        sp.GetRequiredService<OddsApiIoClient>().TemChave.Should().BeFalse();
        sp.GetRequiredService<IOptions<OddsApiIoOpcoes>>().Value.WebSocket.Should().BeFalse();
    }

    [Theory]
    [InlineData(null, "simulado")]
    [InlineData("simulado", "simulado")]
    [InlineData("theoddsapi", "the-odds-api")]
    [InlineData("apifootball", "api-football")]
    public void Outras_fontes_seguem_intactas(string? fonte, string nome)
    {
        var sp = Registrar(new() { ["Feed:Fonte"] = fonte });
        sp.GetRequiredService<IOddsFeedSource>().Nome.Should().Be(nome);
        sp.GetService<OddsApiIoClient>().Should().BeNull();
    }

    [Fact]
    public async Task Sem_chave_nao_chama_a_API_e_cai_no_simulado()
    {
        var api = new ApiFalsa();
        var opcoes = Options.Create(new OddsApiIoOpcoes());
        var relogio = new RelogioFixo(Agora);
        var real = new OddsApiIoFeedSource(new OddsApiIoClient(api, opcoes, relogio), opcoes, relogio, NullLoggerFactory.Instance, NovoPrecificador());
        var composta = new FonteOddsComFallback(real, new FeedSimulado(relogio), true, NullLogger<FonteOddsComFallback>.Instance);

        var lote = await composta.BuscarAsync();

        api.Pedidos.Should().BeEmpty();
        composta.Nome.Should().Be("simulado");
        lote.Jogos.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Erro_da_API_com_chave_tambem_cai_no_simulado_sem_derrubar()
    {
        var api = new ApiFalsa();
        for (var i = 0; i < 20; i++) api.Falhas.Enqueue((HttpStatusCode.InternalServerError, null));
        var (real, _) = Fonte(api);
        var composta = new FonteOddsComFallback(real, new FeedSimulado(new RelogioFixo(Agora)), true, NullLogger<FonteOddsComFallback>.Instance);

        (await composta.BuscarAsync()).Jogos.Should().NotBeEmpty();
        composta.Nome.Should().Be("simulado");
    }

    // ---------- apoio ----------

    private static IServiceProvider Registrar(Dictionary<string, string?> valores)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(valores).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        new IngestaoModule().RegistrarServicos(services, config);
        return services.BuildServiceProvider();
    }

    private static (OddsApiIoFeedSource Fonte, OddsApiIoClient Cliente) Fonte(ApiFalsa api, Action<OddsApiIoOpcoes>? ajuste = null)
    {
        var o = new OddsApiIoOpcoes { ApiKey = Chave };
        ajuste?.Invoke(o);
        var opcoes = Options.Create(o);
        var relogio = new RelogioFixo(Agora);
        var cliente = new OddsApiIoClient(api, opcoes, relogio, (t, _) => { api.Esperas.Add(t); return Task.CompletedTask; });
        var fabrica = LoggerFactory.Create(b => b.AddProvider(api.Logs).SetMinimumLevel(LogLevel.Trace));
        return (new OddsApiIoFeedSource(cliente, opcoes, relogio, fabrica, NovoPrecificador()), cliente);
    }

    private static string? Param(string query, string nome)
        => query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
            .Where(p => p[0] == nome).Select(p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : "")).FirstOrDefault();

    /// <summary>odds-api.io falsa: so GET em api.odds-api.io; rotas /v3/bookmakers, /leagues, /events, /odds/multi.</summary>
    private sealed class ApiFalsa : HttpMessageHandler, IHttpClientFactory
    {
        public sealed record Pedido(string Rota, string Query);

        public List<Pedido> Pedidos { get; } = new();
        public List<TimeSpan> Esperas { get; } = new();
        public Queue<(HttpStatusCode Status, int? RetryAfter)> Falhas { get; } = new();
        public LogsFalsos Logs { get; } = new();
        public int QuantosEventos { get; set; } = 1;
        public long? Ausente { get; set; }
        public int Restante { get; set; } = 4900;
        public string CasasJson { get; set; } =
            """[{"name":"Bet365","active":true,"status":"ok"},{"name":"Betfair Exchange","active":true,"status":"ok"},{"name":"ON Sharp","active":true,"status":"ok"}]""";

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            uri.Host.Should().Be("api.odds-api.io");
            request.Method.Should().Be(HttpMethod.Get);
            Pedidos.Add(new Pedido(uri.AbsolutePath, uri.Query));

            HttpResponseMessage resposta;
            if (Falhas.TryDequeue(out var f))
            {
                resposta = new HttpResponseMessage(f.Status) { Content = new StringContent("""{"error":"falha"}""") };
                if (f.RetryAfter is { } s) resposta.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(s));
            }
            else
            {
                resposta = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Corpo(uri)) };
                if (uri.AbsolutePath == "/v3/odds/multi" && Ausente is { } a && (Param(uri.Query, "eventIds") ?? "").Split(',').Contains(a.ToString()))
                    resposta.Headers.Add("X-Missing-Event-Ids", a.ToString());
            }
            resposta.Headers.Add("x-ratelimit-limit", "5000");
            resposta.Headers.Add("x-ratelimit-remaining", Restante.ToString());
            resposta.Headers.Add("x-ratelimit-reset", "2026-12-15T13:00:00Z");
            return Task.FromResult(resposta);
        }

        private IEnumerable<long> Ids => Enumerable.Range(0, QuantosEventos).Select(i => 61300001L + i);

        private string Corpo(Uri uri) => uri.AbsolutePath switch
        {
            "/v3/bookmakers" => CasasJson,
            "/v3/leagues" => Param(uri.Query, "sport") == "football"
                ? """[{"name":"England - Premier League","slug":"england-premier-league","eventsCount":20},{"name":"Japan - J1 League","slug":"japan-j1-league","eventsCount":3}]"""
                : "[]",
            "/v3/events" => Param(uri.Query, "sport") != "football" ? "[]" : Pagina(uri),
            "/v3/odds/multi" => "[" + string.Join(',', (Param(uri.Query, "eventIds") ?? "").Split(',')
                .Select(long.Parse).Where(id => id != Ausente)
                .Select(id => Futebol().Replace("61300001", id.ToString()))) + "]",
            _ => "[]",
        };

        private string Pagina(Uri uri)
        {
            var limit = int.Parse(Param(uri.Query, "limit")!);
            var skip = int.Parse(Param(uri.Query, "skip")!);
            var eventos = Ids.Select(id => $$$"""{"id":{{{id}}},"home":"Arsenal","away":"Chelsea","date":"2026-12-16T20:00:00Z","status":"pending","sport":{"slug":"football"},"league":{"slug":"england-premier-league"}}""")
                .Append("""{"id":99,"home":"A","away":"B","date":"2026-12-16T20:00:00Z","status":"pending","league":{"slug":"japan-j1-league"}}""")
                .Skip(skip).Take(limit);
            return "[" + string.Join(',', eventos) + "]";
        }
    }

    internal sealed class LogsFalsos : ILoggerProvider
    {
        public sealed record Entrada(string Categoria, LogLevel Nivel, string Mensagem);

        private readonly List<Entrada> _entradas = new();
        public IReadOnlyList<Entrada> Entradas { get { lock (_entradas) return _entradas.ToList(); } }
        public IEnumerable<string> Mensagens => Entradas.Select(e => e.Mensagem);

        public ILogger CreateLogger(string categoria) => new Logger(categoria, this);
        public void Dispose() { }

        private sealed class Logger(string categoria, LogsFalsos dono) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel nivel, EventId id, TState estado, Exception? ex, Func<TState, Exception?, string> formatar)
            {
                lock (dono._entradas) dono._entradas.Add(new Entrada(categoria, nivel, formatar(estado, ex)));
            }
        }
    }
}
