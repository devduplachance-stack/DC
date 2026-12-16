using DuplaChance.Carteira;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Ingestao.Vitrine;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Vitrine: ligas principais (whitelist ordenada), Odds Turbinadas e aposta sugerida (combos same-game do modelo, a
// favor da casa, honrados no aceite).
public sealed class VitrineTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private readonly RelogioFixo _relogio = new(Agora);
    private readonly PriceBook _book;
    private readonly PriceBookOddsPort _odds;
    private readonly CriarApostaService _criarAposta;
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public VitrineTests()
    {
        _book = new PriceBook(_relogio);
        _odds = new PriceBookOddsPort(_book, new AjusteOddsFixo());
        _criarAposta = new CriarApostaService(_book, new AjusteOddsFixo(), Options.Create(new CriarApostaOpcoes()), _relogio);
        new WalletService(_bancoCarteira.Db).LiberarCredito(_cliente, new Money(10000m), "credito:1");
    }

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    // Jogo de futebol com os mercados que o combo usa: 1x2, totais 1.5/2.5/3.5, ambas marcam, handicap -1.5 e total do
    // mandante 1.5 (odds com ~5% de margem; o modelo calibra no 1x2 + totais).
    private void Jogo(string id, string sportKey, int horas, decimal casa = 1.80m, decimal empate = 3.60m, decimal fora = 4.20m)
    {
        var f = new FixtureId(id);
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        void M(string tipo, params (string Op, decimal Odd)[] ops)
        {
            var mid = new MarketId($"{id}:{tipo}");
            mercados.Add(new Market(mid, f, tipo, tipo, PriceState.Open));
            foreach (var (op, odd) in ops)
            {
                var sid = new SelectionId($"{mid.Value}:{op}");
                selecoes.Add(new Selection(sid, mid, $"{id} {op}"));
                precos.Add(new Price(sid, odd, PriceState.Open, 7, Agora));
            }
        }
        M("1x2", ("casa", casa), ("empate", empate), ("fora", fora));
        M("total_gols_1.5", ("mais", 1.30m), ("menos", 3.40m));
        M("total_gols_2.5", ("mais", 1.90m), ("menos", 1.90m));
        M("total_gols_3.5", ("mais", 3.20m), ("menos", 1.33m));
        M("ambas_marcam", ("sim", 1.85m), ("nao", 1.95m));
        M("handicap_-1.5", ("casa", 3.40m), ("fora", 1.30m));
        M("total_casa_1.5", ("mais", 2.60m), ("menos", 1.48m));
        M("escanteios_total_9.5", ("mais", 1.90m), ("menos", 1.90m));
        _book.Atualizar(new LoteOdds([new Fixture(f, $"odds-api-io:{sportKey}", $"Casa {id}", $"Fora {id}", Agora.AddHours(horas), FixtureStatus.Scheduled)],
            mercados, selecoes, precos), Agora);
    }

    private MontadorTurbinadas Montador(decimal fator = 1.15m, VitrineOpcoes? o = null, TetosTurbinada? tetos = null, int intervalo = 0)
    {
        o ??= new VitrineOpcoes();
        o.FatorOddTurbinada = fator;
        o.IntervaloMinimoRecalculoSegundos = intervalo;
        return new MontadorTurbinadas(_book, _odds, _criarAposta, _relogio, o, tetos ?? new TetosTurbinada(500m, 1000m, 50000m));
    }

    /// <summary>P conjunta recalculada aqui, pelo modelo calibrado no jogo (independente do montador).</summary>
    private double ProbConjunta(OfertaTurbinada o)
    {
        var jogo = _book.ObterJogo(o.Pernas[0].Jogo)!;
        var m = ModeloGols.Matriz(_criarAposta.Calibracao(jogo)!.Value.Modelo);
        return ModeloGols.ProbabilidadeConjuntaMercados(m, o.Pernas.Select(p =>
            AvaliadorMercado.TipoEOpcao(p.Jogo.Value, p.Mercado.Value, p.Selecao.Value)).ToList())!.Value;
    }

    /// <summary>O preco do Criar aposta (DIY) das mesmas pernas: a referencia riscada da turbinada.</summary>
    private decimal PrecoCriarAposta(OfertaTurbinada o)
        => _criarAposta.Cotar(o.Pernas.Select(p => p.Selecao).ToList()).Cotacao!.Odd;

    /// <summary>Arquetipo pelas pernas: handicap + ambas; favorito marca 2+ (total do time) + over; favorito + over.</summary>
    private static string Arquetipo(OfertaTurbinada o)
        => o.Pernas.Any(p => p.Mercado.Value.Contains(":handicap_")) ? "handicap"
            : o.Pernas.Any(p => p.Mercado.Value.Contains(":total_casa_") || p.Mercado.Value.Contains(":total_fora_")) ? "favGols"
            : "fav+over";

    // ---------- ligas principais ----------

    [Fact]
    public void Whitelist_ordenada_por_sport_key_com_prefixo_para_o_tenis()
    {
        var o = new VitrineOpcoes();
        o.LigasEfetivas().Take(9).Should().Equal("soccer_epl", "soccer_spain_la_liga", "soccer_italy_serie_a", "soccer_germany_bundesliga",
            "soccer_france_ligue_one", "soccer_uefa_champs_league", "soccer_uefa_europa_league", "soccer_brazil_campeonato",
            "soccer_conmebol_copa_libertadores");
        o.Posicao("soccer_epl").Should().Be(0);
        o.Posicao("basketball_nba").Should().BeLessThan(o.Posicao("americanfootball_nfl")!.Value);
        o.Posicao("tennis_atp_wimbledon").Should().NotBeNull();
        o.Posicao("tennis_atp_aus_open_singles").Should().NotBeNull("The Odds API");
        o.Posicao("tennis_atp_paris_masters").Should().NotBeNull();
        o.Posicao("tennis_atp_dubai").Should().BeNull("ATP 500 nao e Masters");
        o.Posicao("soccer_efl_champ").Should().BeNull();
        o.Posicao("soccer_uefa_europa_conference_league").Should().BeNull();

        var conf = new VitrineOpcoes { LigasPrincipais = ["soccer_brazil_campeonato", "soccer_epl"] };
        conf.Posicao("soccer_brazil_campeonato").Should().Be(0);
        conf.Posicao("soccer_spain_la_liga").Should().BeNull();
    }

    // ---------- odds turbinadas (same-game) ----------

    [Fact]
    public void Turbinadas_so_de_ligas_principais_ativas_uma_por_jogo_na_ordem_da_whitelist()
    {
        Jogo("cha", "soccer_efl_champ", 2, 1.50m, 4.00m, 6.00m);        // fora da whitelist
        Jogo("ger", "soccer_germany_bundesliga", 3, 1.60m, 4.00m, 5.00m);
        Jogo("epl", "soccer_epl", 5);
        Jogo("bra", "soccer_brazil_campeonato", 1, 2.10m, 3.20m, 3.40m);
        Jogo("ini", "soccer_epl", -1, 1.40m, 4.50m, 7.00m);              // ja comecou

        var ofertas = Montador().Vigentes();
        // Jogo mais marcante = 1o da whitelist (Premier League), mesmo comecando depois.
        ofertas.Select(o => o.Pernas[0].Jogo.Value).Should().Equal("epl", "ger", "bra");
        ofertas.Should().OnlyContain(o => o.Pernas.Select(p => p.Jogo).Distinct().Count() == 1, "cada turbinada e de UM jogo so");
        ofertas.Should().OnlyContain(o => o.Pernas.Count >= 2 && o.Pernas.Count <= 4);
        ofertas.Should().OnlyContain(o => o.Titulo.StartsWith("Casa "));
        // Deterministico: mesmo book, mesmas ofertas (ids).
        Montador().Vigentes().Select(o => o.Id).Should().Equal(ofertas.Select(o => o.Id));
        Montador(o: new VitrineOpcoes { MaxTurbinadas = 2 }).Vigentes().Should().HaveCount(2);
    }

    [Fact]
    public void Sem_liga_principal_ativa_nao_ha_turbinada()
    {
        Jogo("cha", "soccer_efl_champ", 2, 1.50m, 4.00m, 6.00m);
        Montador().Vigentes().Should().BeEmpty();
        Jogo("epl", "soccer_epl", 2);
        Montador(fator: 1m).Vigentes().Should().BeEmpty("fator <= 1 desliga a promo");
    }

    [Fact]
    public void Turbinada_e_boost_real_acima_do_Criar_aposta_e_limitada_pela_generosidade()
    {
        Jogo("epl", "soccer_epl", 2);
        Jogo("ger", "soccer_germany_bundesliga", 3, 1.60m, 4.00m, 5.00m);
        Jogo("ita", "soccer_italy_serie_a", 4, 2.00m, 3.30m, 3.80m);

        var ofertas = Montador().Vigentes();
        ofertas.Should().HaveCount(3);
        foreach (var o in ofertas)
        {
            var p = (decimal)ProbConjunta(o);
            ((double)o.Probabilidade!.Value).Should().BeApproximately((double)p, 1e-6, "P conjunta do modelo (correlacao pelo placar)");
            o.Pernas.Should().NotContain(x => x.Mercado.Value.Contains("escanteios"), "fora do modelo");
            // O "original" riscado e o preco do Criar aposta das MESMAS pernas (referencia verdadeira).
            var diy = PrecoCriarAposta(o);
            o.OddOriginal.Should().Be(diy);
            o.OddOriginal.Should().BeInRange(2.50m, 15m);
            // Boost real: estritamente acima do DIY, no maximo DIY x fator e no maximo 1/P x 1,05.
            o.OddTurbinada.Should().BeGreaterThan(diy).And.BeLessThanOrEqualTo(diy * 1.15m);
            o.OddTurbinada.Should().BeLessThanOrEqualTo(1m / p * 1.05m);
            o.Hold.Should().BeGreaterThanOrEqualTo(-0.05m, "no pior caso a casa fica ~5% negativa");
        }
    }

    [Fact]
    public void Arquetipos_variam_entre_os_jogos_e_sao_deterministicos_por_jogo()
    {
        Jogo("epl", "soccer_epl", 2);
        Jogo("ger", "soccer_germany_bundesliga", 3, 1.60m, 4.00m, 5.00m);
        Jogo("ita", "soccer_italy_serie_a", 4, 2.00m, 3.30m, 3.80m);

        var ofertas = Montador().Vigentes();
        ofertas.Select(Arquetipo).Distinct().Should().HaveCount(3, "a vitrine nao sai toda igual");
        // Mesmo book, mesmas ofertas e mesmos arquetipos.
        Montador().Vigentes().Select(o => o.Id).Should().Equal(ofertas.Select(o => o.Id));
        // A sugerida de cada jogo tambem e deterministica.
        Montador().Sugerida(new FixtureId("ger"))!.Id.Should().Be(Montador().Sugerida(new FixtureId("ger"))!.Id);
    }

    [Fact]
    public void O_boost_e_limitado_pelo_teto_de_generosidade()
    {
        Jogo("epl", "soccer_epl", 2);
        var o = Montador(fator: 2m).Vigentes().Single();
        var p = (decimal)ProbConjunta(o);
        // x2 passaria muito da justa: o teto segura em (1/P) x 1,05.
        o.OddTurbinada.Should().BeLessThanOrEqualTo(1m / p * 1.05m).And.BeGreaterThan(1m / p * 1.05m - 0.011m);
        o.OddTurbinada.Should().BeGreaterThan(o.OddOriginal);

        // Teto de generosidade 0 (no maximo a justa): ainda acima do DIY, mas nunca acima de 1/P.
        var zero = Montador(fator: 2m, o: new VitrineOpcoes { TetoGenerosidadeTurbinada = 0m }).Vigentes().Single();
        zero.OddTurbinada.Should().BeLessThanOrEqualTo(1m / (decimal)ProbConjunta(zero));
        zero.OddTurbinada.Should().BeGreaterThan(zero.OddOriginal);
    }

    [Fact]
    public void Respeita_os_tetos_da_odd_combinada_e_do_pagamento()
    {
        Jogo("epl", "soccer_epl", 2);
        var tetos = new TetosTurbinada(500m, 4m, 50000m);
        var o = Montador(tetos: tetos).Vigentes().Single();
        o.OddOriginal.Should().BeLessThanOrEqualTo(4m);
        o.OddTurbinada.Should().BeLessThanOrEqualTo(4m);
        o.ValorMaximo.Should().Be(Math.Floor(50000m / o.OddTurbinada * 100m) / 100m);
    }

    // ---------- aposta sugerida do jogo ----------

    [Fact]
    public void Sugerida_sai_so_de_mercados_do_proprio_jogo_no_preco_normal_do_Criar_aposta()
    {
        Jogo("cha", "soccer_efl_champ", 2, 1.50m, 4.00m, 6.00m); // qualquer liga
        Jogo("epl", "soccer_epl", 3);
        var porta = Montador();

        var s = porta.Sugerida(new FixtureId("cha"))!;
        s.Should().NotBeNull();
        s.Id.Should().StartWith("sg-");
        s.Pernas.Should().OnlyContain(p => p.Jogo.Value == "cha" && p.Mercado.Value.StartsWith("cha:"));
        s.Pernas.Count.Should().BeInRange(2, 4);
        // Margem normal: o preco do Criar aposta das mesmas pernas, sem boost e sem riscado.
        s.Fator.Should().Be(1m);
        s.OddTurbinada.Should().Be(PrecoCriarAposta(s));
        s.OddOriginal.Should().Be(s.OddTurbinada);
        s.Hold.Should().BeGreaterThan(0m, "a casa mantem a margem do Criar aposta");
        porta.Vigente(s.Id).Should().BeNull("a sugerida e um Criar aposta comum: cotado de novo no aceite");
        porta.Sugerida(new FixtureId("nao-existe")).Should().BeNull();
    }

    // ---------- aceite ----------

    private decimal _tetoRetorno = 50000m;

    private BetAcceptanceService Aceite(ITurbinadasPort? turbinadas) => new(
        _bancoBilhetes.NovoContexto(), new ContaConsulta(_bancoCarteira.NovoContexto()), _odds,
        new RiskEvaluator(Options.Create(new ParametrosRisco { TetoRetornoPorBilhete = _tetoRetorno })),
        new WalletService(_bancoCarteira.NovoContexto()), _relogio, criarAposta: _criarAposta, turbinadas: turbinadas);

    /// <summary>As pernas da oferta como UM bloco same-game, com a odd combinada vista.</summary>
    private PlacementResult Apostar(ITurbinadasPort? porta, OfertaTurbinada oferta, string? id, decimal valor = 10m,
        decimal? oddVista = null, string? bloco = "b1", params BetSelectionInput[] extras)
    {
        var selecoes = oferta.Pernas.Select(p => new BetSelectionInput(p.Jogo, p.Mercado, p.Selecao, p.OddOriginal, p.Versao,
                bloco, bloco is null ? null : oddVista ?? oferta.OddTurbinada))
            .Concat(extras).ToList();
        return Aceite(porta).Apostar(new BetSlipInput(_cliente, selecoes.Count == 1 ? BetType.Simples : BetType.Multipla, selecoes,
            new Money(valor), $"req-{Guid.NewGuid():N}", Turbinada: id));
    }

    [Fact]
    public void O_aceite_honra_a_odd_turbinada_do_combo_same_game()
    {
        Jogo("epl", "soccer_epl", 2);
        var porta = Montador();
        var oferta = porta.Vigentes().Single();

        var r = Apostar(porta, oferta, oferta.Id, valor: 10m);
        r.Status.Should().Be(PlacementStatus.Aceita, r.Motivo);
        var bilhete = _bancoBilhetes.NovoContexto().Bilhetes.Include(b => b.Selecoes).Single();
        bilhete.OddTotal.Should().Be(oferta.OddTurbinada, "a casa honra a turbinada; nao re-cota");
        bilhete.Tipo.Should().Be(BetType.Simples, "um bloco same-game = uma perna");
        bilhete.Selecoes.Should().HaveCount(oferta.Pernas.Count);
        bilhete.Selecoes.Should().OnlyContain(s => s.PernaSameGame == 1 && s.OddPerna == oferta.OddTurbinada && s.ModeloPerna != null);
        bilhete.PremioPotencial.Should().Be(Math.Round(10m * oferta.OddTurbinada, 2, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public void O_aceite_honra_a_aposta_sugerida_como_Criar_aposta_comum()
    {
        Jogo("cha", "soccer_efl_champ", 2, 1.50m, 4.00m, 6.00m);
        var porta = Montador();
        var s = porta.Sugerida(new FixtureId("cha"))!;
        // Sem id de oferta: o bloco e re-cotado pela casa e da a MESMA odd (margem normal).
        var r = Apostar(porta, s, null);
        r.Status.Should().Be(PlacementStatus.Aceita, r.Motivo);
        r.OddTotal.Should().Be(s.OddTurbinada);
    }

    [Fact]
    public void Sem_a_oferta_vigente_ou_com_outro_bilhete_nao_ha_odd_da_oferta()
    {
        Jogo("epl", "soccer_epl", 2);
        Jogo("ger", "soccer_germany_bundesliga", 3, 1.60m, 4.00m, 5.00m);
        var porta = Montador();
        var oferta = porta.Vigentes().First(o => o.Pernas[0].Jogo.Value == "epl");

        // Sem o id: e um Criar aposta comum, re-cotado pela casa (outra odd) -> "odd mudou".
        Apostar(porta, oferta, null).Motivo.Should().Be("odd mudou");
        // Id desconhecido (o preco mexeu e a oferta virou outra): "odd mudou".
        Apostar(porta, oferta, "tb-velha").Motivo.Should().Be("odd mudou");
        // Pernas a mais, ou fora de um bloco: nao confere.
        var extra = new BetSelectionInput(new FixtureId("ger"), new MarketId("ger:1x2"), new SelectionId("ger:1x2:casa"), 1.60m, 7);
        Apostar(porta, oferta, oferta.Id, extras: extra).Motivo.Should().Be(BetAcceptanceService.MotivoTurbinadaNaoConfere);
        Apostar(porta, oferta, oferta.Id, bloco: null).Motivo.Should().Be(BetAcceptanceService.MotivoTurbinadaNaoConfere);
        // Viu a odd ORIGINAL com o id da turbinada: recusa (a tela mostra a turbinada).
        Apostar(porta, oferta, oferta.Id, oddVista: oferta.OddOriginal).Motivo.Should().Be("odd mudou");

        // Um preco do combo muda: a oferta antiga deixa de valer.
        var perna = oferta.Pernas[0];
        _book.Atualizar(new LoteOdds([], [], [], [new Price(perna.Selecao, perna.OddOriginal + 0.05m, PriceState.Open, 8, Agora)]), Agora);
        Apostar(porta, oferta, oferta.Id).Motivo.Should().Be("odd mudou");
        porta.Vigentes().First(o => o.Pernas[0].Jogo.Value == "epl").Id.Should().NotBe(oferta.Id);
    }

    [Fact]
    public void O_aceite_respeita_o_teto_de_pagamento_da_turbinada()
    {
        _tetoRetorno = 1000m; // o mesmo teto no risco e na oferta (Risco:TetoRetornoPorBilhete, fonte unica)
        Jogo("epl", "soccer_epl", 2);
        var porta = Montador(tetos: new TetosTurbinada(500m, 1000m, 1000m));
        var oferta = porta.Vigentes().Single();
        oferta.ValorMaximo.Should().Be(Math.Floor(1000m / oferta.OddTurbinada * 100m) / 100m);
        Apostar(porta, oferta, oferta.Id, valor: Math.Floor(oferta.ValorMaximo)).Status.Should().NotBe(PlacementStatus.Recusada);
        var acima = Apostar(porta, oferta, oferta.Id, valor: Math.Floor(oferta.ValorMaximo) + 1m);
        acima.Status.Should().Be(PlacementStatus.Recusada);
        acima.Motivo.Should().Contain("teto de pagamento");
    }

    // ---------- cache por ciclo do feed ----------

    [Fact]
    public void As_ofertas_saem_do_cache_do_ciclo_sem_rodar_o_modelo_de_novo()
    {
        Jogo("j1", "soccer_epl", 3);
        Jogo("j2", "soccer_brazil_campeonato", 5);
        var porta = Montador();

        var turbinadas = porta.Vigentes();
        porta.Recalculos.Should().Be(1);
        for (var i = 0; i < 5; i++)
        {
            porta.Vigentes().Select(o => o.Id).Should().Equal(turbinadas.Select(o => o.Id));
            porta.Sugerida(new FixtureId("j1"));
            porta.Sugerida(new FixtureId("j2"));
            porta.Vigente(turbinadas[0].Id).Should().NotBeNull();
        }
        porta.Recalculos.Should().Be(1, "as rotas servem do retrato do ciclo; o modelo so roda quando o feed muda");
    }

    [Fact]
    public void Ciclo_novo_do_feed_invalida_o_cache()
    {
        Jogo("j1", "soccer_epl", 3);
        var porta = Montador();
        var antes = porta.Vigentes().Single();
        var ciclo = _book.Ciclo;

        Jogo("j1", "soccer_epl", 3, casa: 1.70m, empate: 3.80m, fora: 4.80m);

        _book.Ciclo.Should().BeGreaterThan(ciclo);
        var depois = porta.Vigentes().Single();
        porta.Recalculos.Should().Be(2);
        depois.Id.Should().NotBe(antes.Id, "o preco mudou: a oferta e recalculada no ciclo novo");
        porta.Vigentes();
        porta.Recalculos.Should().Be(2);
    }

    [Fact]
    public void Lote_sem_mudanca_nao_abre_ciclo_novo()
    {
        Jogo("j1", "soccer_epl", 3);
        var porta = Montador();
        porta.Vigentes();
        var ciclo = _book.Ciclo;

        Jogo("j1", "soccer_epl", 3);

        _book.Ciclo.Should().Be(ciclo);
        porta.Vigentes();
        porta.Recalculos.Should().Be(1);
    }

    [Fact]
    public void Com_intervalo_minimo_o_retrato_segura_rajadas_do_feed_ate_o_prazo()
    {
        Jogo("j1", "soccer_epl", 3);
        var porta = Montador(intervalo: 5);
        porta.Vigentes();

        Jogo("j1", "soccer_epl", 3, casa: 1.70m, empate: 3.80m, fora: 4.80m);
        porta.Vigentes();
        porta.Recalculos.Should().Be(1, "dentro do intervalo minimo serve o retrato anterior (o aceite valida a versao das pernas)");

        _relogio.Agora = Agora.AddSeconds(6);
        porta.Vigentes();
        porta.Recalculos.Should().Be(2);
    }

    [Fact]
    public async Task Aquecido_recalcula_sozinho_quando_o_feed_muda()
    {
        Jogo("j1", "soccer_epl", 3);
        var o = new VitrineOpcoes { IntervaloMinimoRecalculoSegundos = 0 };
        var porta = new MontadorTurbinadas(_book, _odds, _criarAposta, _relogio, o, new TetosTurbinada(500m, 1000m, 50000m), aquecer: true);
        porta.Vigentes();

        Jogo("j1", "soccer_epl", 3, casa: 1.70m, empate: 3.80m, fora: 4.80m);

        for (var i = 0; i < 100 && porta.Recalculos < 2; i++) await Task.Delay(20);
        porta.Recalculos.Should().Be(2, "o ciclo novo dispara o pre-calculo fora da request");
        porta.Vigentes();
        porta.Recalculos.Should().Be(2, "a request seguinte so le o cache");
    }

    [Fact]
    public async Task Aquecido_a_leitura_nunca_calcula_serve_o_ultimo_retrato_ate_o_pre_calculo_trocar()
    {
        Jogo("j1", "soccer_epl", 3);
        var o = new VitrineOpcoes { IntervaloMinimoRecalculoSegundos = 0 };
        var porta = new MontadorTurbinadas(_book, _odds, _criarAposta, _relogio, o, new TetosTurbinada(500m, 1000m, 50000m), aquecer: true);
        porta.PreAquecer();
        var antes = porta.Vigentes().Single();

        Jogo("j1", "soccer_epl", 3, casa: 1.70m, empate: 3.80m, fora: 4.80m);
        for (var i = 0; i < 100 && porta.Recalculos < 2; i++) await Task.Delay(20);

        porta.Recalculos.Should().Be(2);
        porta.Vigentes().Single().Id.Should().NotBe(antes.Id, "o pre-calculo do ciclo novo ja trocou o retrato");
        porta.Sugerida(new FixtureId("j1"));
        porta.RecalculosSobDemanda.Should().Be(0, "aquecido, nenhuma leitura dispara o modelo");
    }
}

