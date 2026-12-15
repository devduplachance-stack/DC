using DuplaChance.Carteira;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.Escudos;
using DuplaChance.Ingestao.TheOddsApi;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;
using PlacarFinal = DuplaChance.Orquestrador.PlacarFinal;

namespace DuplaChance.Tests;

// Tenis ATP: classificacao, torneios, mapeador (Vencedor 2 vias, Total de games, Handicap de games),
// liquidacao pela contagem de games final (vencedor pelos sets) e o jogo de tenis do simulador ao vivo,
// ponta a ponta (aposta -> games final -> liquidacao -> saldo). Todo teste parte de R$ 500 liberados.
public sealed class TenisTests : IAsyncLifetime, IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly RelogioFixo _relogio = new(DateTimeOffset.UtcNow);
    private readonly PriceBook _book;
    private readonly AtualizadorPrecos _atualizador;
    private readonly WalletService _carteira;
    private readonly BetAcceptanceService _aceitacao;
    private readonly LiquidacaoService _liquidacao;
    private readonly ClientId _cliente = new(Guid.NewGuid());
    private int _requisicao;

    public TenisTests()
    {
        _book = new PriceBook(_relogio);
        _atualizador = new AtualizadorPrecos(new FeedSimulado(_relogio), _book, _relogio);
        _carteira = new WalletService(_bancoCarteira.Db);
        _aceitacao = new BetAcceptanceService(
            _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), new PriceBookOddsPort(_book, new AjusteOddsFixo()),
            new RiskEvaluator(Options.Create(new ParametrosRisco())), _carteira, _relogio,
            Options.Create(new AceiteOpcoes { AtrasoAceiteAoVivoSegundos = 0 }));
        _liquidacao = new LiquidacaoService(_bancoBilhetes.Db, _carteira);
    }

    public async Task InitializeAsync()
    {
        await _atualizador.AtualizarPrecosAsync();
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    // ---------- esporte ----------

    [Theory]
    [InlineData("tennis_atp_aus_open_singles")]
    [InlineData("tennis_atp_wimbledon")]
    [InlineData("tennis_atp_us_open")]
    [InlineData("TENNIS_ATP_FRENCH_OPEN")]
    public void Sport_key_ATP_e_tenis_sem_empate_e_sem_escudo(string sport)
    {
        Esportes.DoSportKey(sport).Should().Be(Esportes.Tenis);
        Esportes.SemEmpate(Esportes.Tenis).Should().BeTrue();
        Esportes.SemEscudo(Esportes.Tenis).Should().BeTrue();
    }

    [Theory]
    [InlineData("tennis_wta_aus_open_singles")] // WTA fica de fora
    [InlineData("tennis_atp")]                   // sem o "_" do prefixo
    public void WTA_e_outras_chaves_nao_viram_tenis(string sport)
        => Esportes.DoSportKey(sport).Should().NotBe(Esportes.Tenis);

    [Fact]
    public void Esporte_do_jogo_de_tenis_sai_do_CompetitionId_e_futebol_continua_com_escudo()
    {
        var jogo = TheOddsApiMapeador.MapearJogo(Evento("tennis_atp_wimbledon", "A", "B"), "tennis_atp_wimbledon");
        Esportes.DoJogo(jogo).Should().Be(Esportes.Tenis);
        Esportes.SemEscudo(Esportes.Futebol).Should().BeFalse();
        Esportes.SemEmpate(Esportes.Futebol).Should().BeFalse();
    }

    // ---------- torneios ----------

    [Theory]
    [InlineData("tennis_atp_aus_open_singles", "Australian Open")]
    [InlineData("tennis_atp_french_open", "Roland Garros")]
    [InlineData("tennis_atp_wimbledon", "Wimbledon")]
    [InlineData("tennis_atp_us_open", "US Open")]
    [InlineData("tennis_atp_finals", "ATP Finals")]
    [InlineData("tennis_atp_italian_open", "Masters 1000 de Roma")]
    [InlineData("tennis_atp_qatar_open", "Qatar Open")]
    [InlineData("tennis_atp_some_new_cup", "Some New Cup")] // fallback: title-case do resto da chave
    public void Nome_do_torneio_pelo_mapa_ou_title_case(string sport, string nome)
    {
        LigasTheOddsApi.NomeTorneioAtp(sport).Should().Be(nome);
        var liga = LigasTheOddsApi.DoSport(sport)!;
        liga.Nome.Should().Be(nome);
        liga.Pais.Should().BeNull();
        liga.Slug.Should().Be(sport);
        liga.IdTheSportsDb.Should().BeNull();
        liga.BadgeUrlOverride.Should().BeNull();
    }

    [Fact]
    public void Torneio_de_tenis_nao_entra_no_mapa_de_escudos_de_liga()
    {
        LigasTheOddsApi.PorSlug("tennis_atp_wimbledon").Should().BeNull();
        LigasTheOddsApi.Todas.Should().NotContain(l => l.SportKey.StartsWith("tennis_"));
    }

    [Fact]
    public void Torneios_ativos_so_ATP_ativo_do_grupo_Tennis_e_sem_outrights()
    {
        var sports = new[]
        {
            new OaSport("tennis_atp_aus_open_singles", "Tennis", "ATP Australian Open", true, false),
            new OaSport("tennis_atp_wimbledon", "Tennis", "ATP Wimbledon", false, false),    // inativo
            new OaSport("tennis_wta_aus_open_singles", "Tennis", "WTA Australian Open", true, false), // WTA
            new OaSport("tennis_atp_winner", "Tennis", "ATP winner", true, true),            // outright
            new OaSport("soccer_epl", "Soccer", "EPL", true, false),
        };

        TheOddsApiFeedSource.TorneiosAtpAtivos(sports).Should().Equal("tennis_atp_aus_open_singles");
        TheOddsApiFeedSource.TorneiosAtpAtivos([]).Should().BeEmpty(); // dezembro: nenhum, e esperado
    }

    // ---------- mapeador ----------

    private static OaEvento Evento(string sport, string casa, string fora, params OaMercado[] mercados) => new(
        $"ev-{sport}", sport, null, Agora.AddDays(1), casa, fora,
        [new OaBookmaker("casa1", "Casa 1", Agora, mercados)]);

    private static OaMercado H2h(params (string Nome, decimal Odd)[] o)
        => new(TheOddsApiMapeador.MercadoH2h, null, o.Select(x => new OaOutcome(x.Nome, x.Odd, null)).ToList());

    private static OaMercado Totais(params (decimal Linha, decimal Mais, decimal Menos)[] l)
        => new(TheOddsApiMapeador.MercadoTotals, null, l
            .SelectMany(x => new[] { new OaOutcome("Over", x.Mais, x.Linha), new OaOutcome("Under", x.Menos, x.Linha) })
            .ToList());

    private static OaMercado Spreads(params (string Nome, decimal Odd, decimal Linha)[] o)
        => new(TheOddsApiMapeador.MercadoSpreads, null, o.Select(x => new OaOutcome(x.Nome, x.Odd, x.Linha)).ToList());

    private static LoteOdds MontarTenis(int linhas = 1) => TheOddsApiMapeador.MontarLote(
        [Evento("tennis_atp_aus_open_singles", "Jannik Sinner", "Carlos Alcaraz",
            H2h(("Jannik Sinner", 1.80m), ("Carlos Alcaraz", 2.05m)),
            Totais((21.5m, 1.60m, 2.30m), (22.5m, 1.87m, 1.93m), (23.5m, 2.20m, 1.65m)),
            Spreads(("Jannik Sinner", 1.90m, -1.5m), ("Carlos Alcaraz", 1.90m, 1.5m),
                ("Jannik Sinner", 2.30m, -3.5m), ("Carlos Alcaraz", 1.60m, 3.5m)))],
        "tennis_atp_aus_open_singles", null, Agora, linhas).Lote;

    [Fact]
    public void H2h_totals_spreads_viram_Vencedor_2_vias_Total_de_games_e_Handicap_de_games_sem_Dupla_chance()
    {
        var lote = MontarTenis();
        const string j = "oa-ev-tennis_atp_aus_open_singles";

        lote.Mercados.Select(m => (m.Tipo, m.Nome)).Should().Equal(
            ("vencedor_partida", "Vencedor"),
            ("total_games_22.5", "Total de games 22.5"),
            ("handicap_games_-1.5", "Handicap de games (Jannik Sinner -1.5)"));
        lote.Mercados.Should().NotContain(m => m.Tipo == "dupla_chance" || m.Tipo == "1x2" || m.Tipo == "ambas_marcam");
        lote.Selecoes.Select(s => (s.Id.Value, s.Rotulo)).Should().Equal(
            ($"{j}:vencedor_partida:casa", "Jannik Sinner"),
            ($"{j}:vencedor_partida:fora", "Carlos Alcaraz"),
            ($"{j}:total_games_22.5:mais", "Mais de 22.5 games"),
            ($"{j}:total_games_22.5:menos", "Menos de 22.5 games"),
            ($"{j}:handicap_games_-1.5:casa", "Jannik Sinner -1.5 games"),
            ($"{j}:handicap_games_-1.5:fora", "Carlos Alcaraz +1.5 games"));
        lote.Precos.Select(p => p.Odd).Should().Equal(1.80m, 2.05m, 1.87m, 1.93m, 1.90m, 1.90m);
    }

    [Fact]
    public void Jogo_de_tenis_e_Jogador_A_x_Jogador_B_sem_escudo_nem_logo_do_torneio()
    {
        var jogo = MontarTenis().Jogos.Should().ContainSingle().Subject;

        (jogo.Mandante, jogo.Visitante).Should().Be(("Jannik Sinner", "Carlos Alcaraz"));
        jogo.Liga.Should().Be("Australian Open");
        jogo.LigaLogoUrl.Should().BeNull();
        jogo.MandanteLogoUrl.Should().BeNull();
        jogo.VisitanteLogoUrl.Should().BeNull();
    }

    [Fact]
    public void Total_de_games_centra_na_linha_mais_equilibrada()
    {
        MontarTenis(linhas: 3).Mercados.Where(m => m.Tipo.StartsWith("total_games_")).Select(m => m.Tipo)
            .Should().Equal("total_games_21.5", "total_games_22.5", "total_games_23.5");
    }

    [Fact]
    public void Handicap_de_games_com_linha_de_quarto()
    {
        var lote = TheOddsApiMapeador.MontarLote(
            [Evento("tennis_atp_us_open", "A", "B", H2h(("A", 1.5m), ("B", 2.6m)),
                Spreads(("A", 1.95m, -2.25m), ("B", 1.87m, 2.25m)))],
            "tennis_atp_us_open", null, Agora).Lote;

        lote.Mercados.Select(m => m.Tipo).Should().Equal("vencedor_partida", "handicap_games_-2.25");
        lote.Selecoes.Where(s => s.MarketId.Value.EndsWith("handicap_games_-2.25")).Select(s => s.Rotulo)
            .Should().Equal("A -2.25 games", "B +2.25 games");
    }

    [Fact]
    public void H2h_de_tenis_com_Draw_fica_de_fora()
    {
        var lote = TheOddsApiMapeador.MontarLote(
            [Evento("tennis_atp_us_open", "A", "B", H2h(("A", 1.5m), ("Draw", 30m), ("B", 2.6m)))],
            "tennis_atp_us_open", null, Agora).Lote;

        lote.Mercados.Should().BeEmpty();
    }

    // ---------- liquidacao (avaliador) ----------

    private static ResultadoSelecao Avaliar(string tipo, string opcao, int gc, int gf, int? sc = null, int? sf = null)
    {
        var (r, foraDeEscopo) = AvaliadorMercado.Padrao.Avaliar(tipo, opcao, new PlacarFinal(gc, gf, sc, sf));
        foraDeEscopo.Should().BeFalse($"{tipo}:{opcao} deveria ser conhecido");
        return r;
    }

    [Theory]
    [InlineData(12, 7, 2, 0, SettlementResult.Won, SettlementResult.Lost)]   // 6-3 6-4
    [InlineData(14, 17, 1, 2, SettlementResult.Lost, SettlementResult.Won)]  // 6-4 3-6 5-7
    [InlineData(14, 12, 1, 2, SettlementResult.Lost, SettlementResult.Won)]  // 6-0 4-6 4-6: mais games e perde nos sets
    [InlineData(14, 18, 2, 1, SettlementResult.Won, SettlementResult.Lost)]  // 7-6 0-6 7-6: menos games e vence
    public void Vencedor_pelos_sets_e_nao_pelos_games(int gc, int gf, int sc, int sf, SettlementResult casa, SettlementResult fora)
    {
        Avaliar("vencedor_partida", "casa", gc, gf, sc, sf).Resultado.Should().Be(casa);
        Avaliar("vencedor_partida", "fora", gc, gf, sc, sf).Resultado.Should().Be(fora);
    }

    [Fact]
    public void Vencedor_sem_sets_vai_para_liquidacao_manual()
    {
        var (_, foraDeEscopo) = AvaliadorMercado.Padrao.Avaliar("vencedor_partida", "casa", new PlacarFinal(12, 7));
        foraDeEscopo.Should().BeTrue();
    }

    [Theory]
    [InlineData("total_games_22.5", 12, 11, SettlementResult.Won, SettlementResult.Lost)]  // 23 games: acima
    [InlineData("total_games_22.5", 12, 9, SettlementResult.Lost, SettlementResult.Won)]   // 21: abaixo
    [InlineData("total_games_22.0", 12, 10, SettlementResult.Void, SettlementResult.Void)] // 22: push
    [InlineData("total_games_22.25", 12, 10, SettlementResult.HalfLost, SettlementResult.HalfWon)] // 22: 22 push, 22.5 abaixo
    [InlineData("total_games_22.75", 13, 10, SettlementResult.HalfWon, SettlementResult.HalfLost)] // 23: 22.5 acima, 23 push
    public void Total_de_games_acima_abaixo_push_e_quarto(string tipo, int gc, int gf, SettlementResult mais, SettlementResult menos)
    {
        Avaliar(tipo, "mais", gc, gf, 2, 0).Resultado.Should().Be(mais);
        Avaliar(tipo, "menos", gc, gf, 2, 0).Resultado.Should().Be(menos);
    }

    [Theory]
    [InlineData("handicap_games_-1.5", 12, 10, SettlementResult.Won, SettlementResult.Lost)]   // +2
    [InlineData("handicap_games_-1.5", 12, 11, SettlementResult.Lost, SettlementResult.Won)]   // +1
    [InlineData("handicap_games_-2.0", 12, 10, SettlementResult.Void, SettlementResult.Void)]  // +2: push
    [InlineData("handicap_games_-1.75", 12, 10, SettlementResult.HalfWon, SettlementResult.HalfLost)] // -1.5 ganha, -2 push
    [InlineData("handicap_games_+2.25", 10, 12, SettlementResult.HalfWon, SettlementResult.HalfLost)] // -2: +2 push, +2.5 ganha
    public void Handicap_de_games_inclusive_linha_de_quarto(string tipo, int gc, int gf, SettlementResult casa, SettlementResult fora)
    {
        Avaliar(tipo, "casa", gc, gf, 2, 1).Resultado.Should().Be(casa);
        Avaliar(tipo, "fora", gc, gf, 2, 1).Resultado.Should().Be(fora);
    }

    // ---------- jogo de tenis do simulador ----------

    private static readonly SimuladorAoVivoOpcoes OpcoesTenis = new()
    {
        Tenis = true, Jogos = 1, DuracaoMinSegundos = 60, DuracaoMaxSegundos = 60,
        EventoMinSegundos = 5, EventoMaxSegundos = 5, SuspensaoMinSegundos = 2, SuspensaoMaxSegundos = 2,
    };

    private MercadoNoBook Mercado(string jogo, string prefixo)
        => _book.Listar().Single(j => j.Jogo.Id.Value == jogo).Mercados.Single(m => m.Mercado.Tipo.StartsWith(prefixo));

    [Fact]
    public void Simulador_poe_um_jogo_de_tenis_ao_vivo_fora_das_vagas_do_futebol_com_os_mercados_de_tenis()
    {
        var motor = new MotorAoVivo(_book, new Random(3), OpcoesTenis);
        motor.Passo(_relogio.Agora);

        var tenis = _book.Listar().Single(j => j.Jogo.Id.Value.StartsWith(MotorAoVivo.PrefixoJogoTenis));
        tenis.Jogo.Status.Should().Be(FixtureStatus.Live);
        Esportes.DoJogo(tenis.Jogo).Should().Be(Esportes.Tenis);
        tenis.Jogo.Liga.Should().Be("ATP Finals");
        tenis.Jogo.MandanteLogoUrl.Should().BeNull();
        var tipos = tenis.Mercados.Select(m => m.Mercado.Tipo).ToList();
        tipos.Should().HaveCount(4).And.Contain("vencedor_partida");
        tipos.Should().ContainSingle(t => t.StartsWith("total_games_") && t.EndsWith(".5"));
        tipos.Where(t => t.StartsWith("handicap_games_")).Select(EhQuarto).Should().BeEquivalentTo([false, true]);
        tenis.Mercados.Single(m => m.Mercado.Tipo == "vencedor_partida").Selecoes.Select(s => s.Selecao.Rotulo)
            .Should().Equal(tenis.Jogo.Mandante, tenis.Jogo.Visitante);
        tenis.Mercados.Should().OnlyContain(m => m.Mercado.AoVivo && m.Aberto)
            .And.OnlyContain(m => m.Selecoes.All(s => s.Preco!.Odd > 1m));
        tenis.Mercados.Should().NotContain(m => m.Mercado.Tipo == "dupla_chance");
        // O futebol segue com a vaga dele (Jogos = 1) e o tenis fica alem dela.
        motor.JogosAoVivo.Should().HaveCount(2);
        _book.Listar().Count(j => j.Jogo.Status == FixtureStatus.Live && !j.Jogo.Id.Value.StartsWith("atp-")).Should().Be(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Partida_simulada_e_plausivel_melhor_de_3_com_sets_validos(int semente)
    {
        var p = MotorAoVivo.SimularPartida(new Random(semente), 0.5);

        new[] { p.SetsCasa, p.SetsFora }.Max().Should().Be(2);
        p.Sets.Count.Should().BeInRange(2, 3);
        foreach (var (c, f) in p.Sets)
        {
            var (v, d) = (Math.Max(c, f), Math.Min(c, f));
            (v == 6 && d <= 4 || v == 7 && d is 5 or 6).Should().BeTrue($"set {c}-{f}");
        }
        p.GamesCasa.Should().Be(p.Sets.Sum(s => s.Casa));
        p.GamesFora.Should().Be(p.Sets.Sum(s => s.Fora));
        (p.GamesCasa + p.GamesFora).Should().BeInRange(12, 39);
    }

    [Fact]
    public void Ponta_a_ponta_aposta_no_tenis_simulado_games_final_liquidacao_e_saldo()
    {
        var fins = new List<JogoEncerrado>();
        var motor = new MotorAoVivo(_book, new Random(11), OpcoesTenis, fins.Add);
        var inicio = _relogio.Agora;
        motor.Passo(inicio);
        var jogo = _book.Listar().Single(j => j.Jogo.Id.Value.StartsWith(MotorAoVivo.PrefixoJogoTenis)).Jogo.Id.Value;

        // Aposta: Vencedor (mandante), Mais no Total de games e o Handicap de games de quarto do mandante.
        var vencedor = Apostar(100m, $"{jogo}:vencedor_partida:casa");
        var total = Mercado(jogo, "total_games_");
        var mais = Apostar(100m, $"{total.Mercado.Id.Value}:mais");
        var quarto = _book.Listar().Single(j => j.Jogo.Id.Value == jogo).Mercados
            .Single(m => m.Mercado.Tipo.StartsWith("handicap_games_") && EhQuarto(m.Mercado.Tipo));
        var hcp = Apostar(100m, $"{quarto.Mercado.Id.Value}:casa");
        Saldo().Should().Be(200m);
        var odds = new[] { vencedor, mais, hcp }.ToDictionary(id => id, id => Bilhete(id).Selecoes.Single().Odd);

        // A partida corre ate o encerrador: placar = contagem de games final, com os sets.
        for (var t = 1; t <= 120 && !fins.Any(f => f.JogoId.Value == jogo); t++)
        {
            _relogio.Agora = inicio.AddSeconds(t);
            motor.Passo(_relogio.Agora);
        }
        var fim = fins.Should().ContainSingle(f => f.JogoId.Value == jogo).Subject; // o futebol simulado encerra por conta propria
        fim.JogoId.Value.Should().Be(jogo);
        fim.SetsCasa.Should().NotBeNull();
        (fim.SetsCasa!.Value == 2 ^ fim.SetsFora == 2).Should().BeTrue();
        (fim.PlacarCasa + fim.PlacarFora).Should().BeGreaterThanOrEqualTo(12);
        _book.Listar().Should().NotContain(j => j.Jogo.Id.Value == jogo);

        var r = _liquidacao.LiquidarJogo(fim, _relogio.Agora);

        // Esperado pelas regras, a partir do placar final.
        var placar = new PlacarFinal(fim.PlacarCasa, fim.PlacarFora, fim.SetsCasa, fim.SetsFora);
        decimal Retorno(Guid id, string tipo, string opcao)
        {
            var (res, _) = AvaliadorMercado.Padrao.Avaliar(tipo, opcao, placar);
            return res.Resultado switch
            {
                SettlementResult.Won => Math.Round(100m * odds[id], 2),
                SettlementResult.Void => 100m,
                SettlementResult.HalfWon => Math.Round((100m * odds[id] + 100m) / 2, 2),
                SettlementResult.HalfLost => 50m,
                _ => 0m,
            };
        }
        var esperado = Retorno(vencedor, "vencedor_partida", "casa")
            + Retorno(mais, total.Mercado.Tipo, "mais")
            + Retorno(hcp, quarto.Mercado.Tipo, "casa");

        r.BilhetesLiquidados.Should().HaveCount(3);
        Bilhete(vencedor).Status.Should().Be(fim.SetsCasa > fim.SetsFora ? StatusBilhete.Ganho : StatusBilhete.Perdido);
        Saldo().Should().Be(200m + esperado);
        _bancoBilhetes.Db.ResultadosJogo.AsNoTracking().Single(x => x.JogoId == jogo)
            .Should().Match<ResultadoJogo>(x => x.SetsCasa == fim.SetsCasa && x.SetsFora == fim.SetsFora);
    }

    [Fact]
    public void Encerrar_tenis_sem_sets_deixa_o_Vencedor_na_manual_e_liquida_games()
    {
        var motor = new MotorAoVivo(_book, new Random(5), new SimuladorAoVivoOpcoes
        {
            Tenis = true, Jogos = 1, DuracaoMinSegundos = 100_000, DuracaoMaxSegundos = 100_000,
        });
        motor.Passo(_relogio.Agora);
        var jogo = _book.Listar().Single(j => j.Jogo.Id.Value.StartsWith(MotorAoVivo.PrefixoJogoTenis)).Jogo.Id.Value;
        var total = Mercado(jogo, "total_games_").Mercado;
        var vencedor = Apostar(100m, $"{jogo}:vencedor_partida:casa");
        var mais = Apostar(100m, $"{total.Id.Value}:mais");

        _liquidacao.LiquidarJogo(new JogoEncerrado(new FixtureId(jogo), 30, 28, StatusEncerramento.Encerrado), _relogio.Agora);

        Bilhete(vencedor).Selecoes.Single().AguardandoManual.Should().BeTrue();
        Bilhete(mais).Status.Should().Be(StatusBilhete.Ganho); // 58 games: acima de qualquer linha simulada
    }

    // ---------- desistencia / W.O. ----------

    [Theory]
    // tipo, opcao, sets completos (casa, fora), quem avanca -> resultado
    [InlineData("vencedor_partida", "casa", 1, 0, "casa", SettlementResult.Won)]
    [InlineData("vencedor_partida", "fora", 1, 0, "casa", SettlementResult.Lost)]
    [InlineData("vencedor_partida", "fora", 1, 0, "fora", SettlementResult.Won)]  // vale quem avanca, nao o placar de sets
    [InlineData("vencedor_partida", "casa", 1, 1, "fora", SettlementResult.Lost)]
    [InlineData("vencedor_partida", "casa", 0, 0, "casa", SettlementResult.Void)]  // nenhum set completo
    [InlineData("total_games_22.5", "mais", 1, 0, "casa", SettlementResult.Void)]
    [InlineData("total_games_22.25", "menos", 1, 1, "fora", SettlementResult.Void)]
    [InlineData("handicap_games_-1.5", "casa", 1, 0, "casa", SettlementResult.Void)]
    [InlineData("handicap_games_+2.75", "fora", 0, 0, "fora", SettlementResult.Void)]
    public void Desistencia_Vencedor_para_quem_avanca_com_1_set_e_games_sempre_devolvidos(
        string tipo, string opcao, int sc, int sf, string avanca, SettlementResult esperado)
    {
        var r = AvaliadorTenis.AvaliarDesistencia(tipo, opcao, sc, sf, avanca)!;
        r.Resultado.Should().Be(esperado);
        r.FatorDevolucao.Should().Be(esperado == SettlementResult.Void ? 1m : 0m);
    }

    [Fact]
    public void Desistencia_sem_o_lado_que_avanca_deixa_o_Vencedor_na_manual()
        => AvaliadorTenis.AvaliarDesistencia("vencedor_partida", "casa", 1, 0, null).Should().BeNull();

    /// <summary>Jogo de tenis simulado ao vivo (sem encerrar sozinho); devolve o id e o tipo do total de games.</summary>
    private (string Jogo, string Total, string Handicap) JogoDeTenis()
    {
        new MotorAoVivo(_book, new Random(5), new SimuladorAoVivoOpcoes
        {
            Tenis = true, Jogos = 1, DuracaoMinSegundos = 100_000, DuracaoMaxSegundos = 100_000,
        }).Passo(_relogio.Agora);
        var jogo = _book.Listar().Single(j => j.Jogo.Id.Value.StartsWith(MotorAoVivo.PrefixoJogoTenis)).Jogo.Id.Value;
        var handicap = _book.Listar().Single(j => j.Jogo.Id.Value == jogo).Mercados.First(m => m.Mercado.Tipo.StartsWith("handicap_games_"));
        return (jogo, Mercado(jogo, "total_games_").Mercado.Tipo, handicap.Mercado.Tipo);
    }

    private Money ResultadoCliente() => new BilheteConsulta(_bancoBilhetes.Db)
        .ResultadoLiquidado(_cliente, _relogio.Agora.AddDays(-1), _relogio.Agora.AddDays(1));

    private Money ResultadoCasa() => new BilheteConsulta(_bancoBilhetes.Db)
        .ResultadoCasa(_relogio.Agora.AddDays(-1), _relogio.Agora.AddDays(1), _cliente);

    private List<LedgerType> Creditos() => _bancoCarteira.Db.Lancamentos
        .Where(x => x.ClientId == _cliente.Value && x.Valor > 0 && x.Tipo != LedgerType.CreditoLiberado)
        .OrderBy(x => x.Id).Select(x => x.Tipo).ToList();

    private LiquidacaoJogoResultado Desistir(string jogo, int gc, int gf, int sc, int sf, string avanca)
        => _liquidacao.LiquidarJogo(new JogoEncerrado(new FixtureId(jogo), gc, gf, StatusEncerramento.Desistencia,
            SetsCasa: sc, SetsFora: sf, VencedorDesistencia: avanca), _relogio.Agora);

    [Fact]
    public void Desistencia_com_1_set_completo_paga_o_Vencedor_de_quem_avanca_e_devolve_os_games()
    {
        var (jogo, total, handicap) = JogoDeTenis();
        var vencedorCasa = Apostar(100m, $"{jogo}:vencedor_partida:casa");
        var vencedorFora = Apostar(100m, $"{jogo}:vencedor_partida:fora");
        var mais = Apostar(100m, $"{jogo}:{total}:mais");
        var hcp = Apostar(100m, $"{jogo}:{handicap}:casa");
        Saldo().Should().Be(100m);
        var oddCasa = Bilhete(vencedorCasa).Selecoes.Single().Odd;

        // 6-4 e 2-1 no 2o set: o visitante desiste, o mandante avanca.
        var r = Desistir(jogo, 8, 5, 1, 0, "casa");

        r.BilhetesLiquidados.Should().HaveCount(4);
        Bilhete(vencedorCasa).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(vencedorCasa).ValorPago.Should().Be(Math.Round(100m * oddCasa, 2));
        Bilhete(vencedorFora).Status.Should().Be(StatusBilhete.Perdido);
        foreach (var id in new[] { mais, hcp })
        {
            var b = Bilhete(id);
            b.Status.Should().Be(StatusBilhete.Devolvido);
            b.ValorPago.Should().Be(100m);
            b.Selecoes.Single().Resultado.Should().Be(SettlementResult.Void);
        }

        // Carteira: 100 + premio do Vencedor + 2 stakes devolvidos. GGR: so o Vencedor mexe (os games zeram).
        var premio = Math.Round(100m * oddCasa, 2);
        Saldo().Should().Be(100m + premio + 200m);
        Creditos().Should().BeEquivalentTo([LedgerType.Premio, LedgerType.ApostaDevolvida, LedgerType.ApostaDevolvida]);
        ResultadoCliente().Should().Be(new Money(premio - 100m - 100m)); // +ganho do casa, -100 do fora
        ResultadoCasa().Should().Be(new Money(200m - premio));
    }

    [Fact]
    public void Desistencia_sem_set_completo_devolve_tambem_o_Vencedor()
    {
        var (jogo, total, _) = JogoDeTenis();
        var vencedor = Apostar(100m, $"{jogo}:vencedor_partida:fora");
        var mais = Apostar(100m, $"{jogo}:{total}:mais");

        Desistir(jogo, 3, 2, 0, 0, "fora"); // 3-2 no 1o set

        foreach (var id in new[] { vencedor, mais })
        {
            Bilhete(id).Status.Should().Be(StatusBilhete.Devolvido);
            Bilhete(id).ValorPago.Should().Be(100m);
        }
        Saldo().Should().Be(500m);
        Creditos().Should().Equal(LedgerType.ApostaDevolvida, LedgerType.ApostaDevolvida);
        ResultadoCliente().Should().Be(Money.Zero);
        ResultadoCasa().Should().Be(Money.Zero);
    }

    [Fact]
    public void Desistencia_gravada_reconcilia_com_quem_avanca()
    {
        var (jogo, _, _) = JogoDeTenis();
        var vencedor = Apostar(100m, $"{jogo}:vencedor_partida:fora");

        // So o registro (o evento em memoria "se perdeu"): a reconciliacao liquida pelo que foi gravado.
        _liquidacao.RegistrarResultado(new JogoEncerrado(new FixtureId(jogo), 6, 9, StatusEncerramento.Desistencia,
            SetsCasa: 0, SetsFora: 1, VencedorDesistencia: "fora"), _relogio.Agora);
        _liquidacao.Reconciliar(_relogio.Agora);

        Bilhete(vencedor).Status.Should().Be(StatusBilhete.Ganho);
        _bancoBilhetes.Db.ResultadosJogo.AsNoTracking().Single(x => x.JogoId == jogo)
            .Should().Match<ResultadoJogo>(x => x.Status == StatusEncerramento.Desistencia && x.VencedorDesistencia == "fora");
    }

    [Theory]
    [InlineData(StatusEncerramento.Cancelado)]
    [InlineData(StatusEncerramento.Abandonado)]
    public void Regressao_futebol_cancelado_ou_abandonado_continua_anulando_tudo(StatusEncerramento status)
    {
        var ids = new[] { "fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais", "fla-cor:dupla_chance:1x" }
            .Select(sel => Apostar(100m, sel)).ToList();

        _liquidacao.LiquidarJogo(new JogoEncerrado(new FixtureId("fla-cor"), 3, 0, status), _relogio.Agora);

        ids.Should().OnlyContain(id => Bilhete(id).Status == StatusBilhete.Devolvido && Bilhete(id).ValorPago == 100m);
        Saldo().Should().Be(500m);
        ResultadoCasa().Should().Be(Money.Zero);
    }

    [Fact]
    public void Tenis_abandonado_continua_anulando_tudo_inclusive_o_Vencedor()
    {
        var (jogo, total, _) = JogoDeTenis();
        var vencedor = Apostar(100m, $"{jogo}:vencedor_partida:casa");
        var mais = Apostar(100m, $"{jogo}:{total}:mais");

        _liquidacao.LiquidarJogo(new JogoEncerrado(new FixtureId(jogo), 8, 5, StatusEncerramento.Abandonado,
            SetsCasa: 1, SetsFora: 0), _relogio.Agora);

        Bilhete(vencedor).Status.Should().Be(StatusBilhete.Devolvido);
        Bilhete(mais).Status.Should().Be(StatusBilhete.Devolvido);
    }

    [Fact]
    public void Simulador_emite_um_jogo_de_tenis_por_desistencia_no_2o_set_e_o_seguinte_normal()
    {
        var fins = new List<JogoEncerrado>();
        var motor = new MotorAoVivo(_book, new Random(21), new SimuladorAoVivoOpcoes
        {
            Tenis = true, TenisDesistencia = true, Jogos = 1, DuracaoMinSegundos = 30, DuracaoMaxSegundos = 30,
            EventoMinSegundos = 5, EventoMaxSegundos = 5, SuspensaoMinSegundos = 2, SuspensaoMaxSegundos = 2,
        }, fins.Add);
        var inicio = _relogio.Agora;
        for (var t = 0; t <= 200 && fins.Count(f => f.JogoId.Value.StartsWith("atp-")) < 2; t++)
            motor.Passo(inicio.AddSeconds(t));

        var tenis = fins.Where(f => f.JogoId.Value.StartsWith(MotorAoVivo.PrefixoJogoTenis)).ToList();
        tenis.Should().HaveCount(2);
        var w = tenis[0];
        w.Status.Should().Be(StatusEncerramento.Desistencia);
        (w.SetsCasa + w.SetsFora).Should().Be(1); // um set completo, o 2o em andamento
        w.VencedorDesistencia.Should().BeOneOf("casa", "fora");
        (w.PlacarCasa + w.PlacarFora).Should().BeInRange(7, 24);
        tenis[1].Status.Should().Be(StatusEncerramento.Encerrado);
        tenis[1].VencedorDesistencia.Should().BeNull();
        new[] { tenis[1].SetsCasa, tenis[1].SetsFora }.Max().Should().Be(2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Corte_da_desistencia_tem_1_set_completo_e_avanca_quem_lidera_em_games(int semente)
    {
        var p = MotorAoVivo.ComDesistencia(MotorAoVivo.SimularPartida(new Random(semente), 0.5), new Random(semente));

        p.Sets.Should().HaveCount(1);
        p.Games.Count.Should().BeGreaterThan(p.Sets[0].Casa + p.Sets[0].Fora);
        p.Avanca.Should().Be(p.GamesCasa >= p.GamesFora ? "casa" : "fora");
    }

    // ---------- escudos ----------

    [Fact]
    public void Catalogo_de_escudos_ignora_os_jogadores_de_tenis()
    {
        new MotorAoVivo(_book, new Random(3), OpcoesTenis).Passo(_relogio.Agora);
        var tenis = _book.Listar().Single(j => j.Jogo.Id.Value.StartsWith(MotorAoVivo.PrefixoJogoTenis)).Jogo;
        var catalogo = new CatalogoTimesDoBook(_book, []);

        catalogo.Buscar(SlugEscudo.Slug(tenis.Mandante)).Should().BeNull();
        catalogo.Buscar(SlugEscudo.Slug(tenis.Visitante)).Should().BeNull();
        catalogo.Buscar(SlugEscudo.Slug("Flamengo")).Should().NotBeNull(); // futebol segue
    }

    // ---------- apoio ----------

    /// <summary>Linha de quarto: "handicap_games_-1.75" -> true; "handicap_games_-1.5" -> false.</summary>
    private static bool EhQuarto(string tipo)
    {
        var l = decimal.Parse(tipo[(tipo.LastIndexOf('_') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        return l * 2 != decimal.Truncate(l * 2);
    }

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;

    private Bilhete Bilhete(Guid id)
    {
        _bancoBilhetes.Db.ChangeTracker.Clear();
        return _bancoBilhetes.Db.Bilhetes.Include(b => b.Selecoes).Single(b => b.Id == id);
    }

    private Guid Apostar(decimal valor, string selecao)
    {
        var partes = selecao.Split(':');
        var r = _aceitacao.Apostar(new BetSlipInput(
            _cliente, BetType.Simples,
            [new BetSelectionInput(new FixtureId(partes[0]), new MarketId($"{partes[0]}:{partes[1]}"),
                new SelectionId(selecao), _book.ObterPreco(new SelectionId(selecao))!.Odd, 1)],
            new Money(valor), $"req-{++_requisicao}"));
        r.Status.Should().Be(PlacementStatus.Aceita, r.Motivo);
        return r.BetId!.Value.Value;
    }
}
