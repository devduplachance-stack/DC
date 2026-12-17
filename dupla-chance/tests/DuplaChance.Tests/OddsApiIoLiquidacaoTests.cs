using System.Net;
using System.Text.Json;
using DuplaChance.Carteira;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.OddsApiIo;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Fase 2, D + E: resultado REAL (score/status do WebSocket) -> JogoEncerrado -> liquidacao existente; cauda
// longa (escanteios/cartoes) pelo POST /settlements/grade. Bilhetes nascem pelo aceite real sobre o book
// alimentado pelo ProcessadorAoVivo; carteira real. Sem rede: o grade responde por um handler falso.
public sealed class OddsApiIoLiquidacaoTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 15, 20, 30, 0, TimeSpan.Zero);
    private static readonly long Ts = Agora.ToUnixTimeSeconds();
    private const string Chave = "chave-grade-de-teste";
    private const long Id = 63017989;
    private const string Jogo = "oi-63017989";
    private const long Id2 = 63017990;
    private const string Jogo2 = "oi-63017990";
    private static readonly LigaResolvida Epl = new("england-premier-league", "soccer_epl", "Premier League", "Inglaterra", "premier-league");
    private static readonly LigaResolvida Atp = new("atp-paris", "tennis_atp_paris", "ATP Paris", null, null);          // melhor de 3
    private static readonly LigaResolvida Slam = new("atp-australian-open", "tennis_atp_australian_open", "ATP Australian Open", null, null); // melhor de 5

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly RelogioFixo _relogio = new(Agora);
    private readonly PriceBook _book;
    private readonly FonteResultados _fonte = new();
    private readonly ProcessadorAoVivo _proc;
    private readonly OddsApiIoOpcoes _opcoes = new() { ApiKey = Chave };
    private readonly GradeFalso _grade = new();
    private readonly LiquidacaoExternaOddsApiIo _porta;
    private readonly WalletService _carteira;
    private readonly PriceBookOddsPort _odds;
    private readonly BetAcceptanceService _aceitacao;
    private readonly AuditoriaFalsa _auditoria = new();
    private readonly LiquidacaoService _liquidacao;
    private readonly ClientId _cliente = new(Guid.NewGuid());
    private int _requisicao;

    public OddsApiIoLiquidacaoTests()
    {
        _book = new PriceBook(_relogio);
        _proc = new ProcessadorAoVivo(_book, _fonte, new Precificador(Options.Create(new PrecificacaoOpcoes())), _opcoes, _relogio,
            NullLogger.Instance);
        var cliente = new OddsApiIoClient(_grade, Options.Create(_opcoes), _relogio, (_, _) => Task.CompletedTask);
        _porta = new LiquidacaoExternaOddsApiIo(cliente, Options.Create(_opcoes), NullLogger<LiquidacaoExternaOddsApiIo>.Instance);
        _carteira = new WalletService(_bancoCarteira.Db);
        _odds = new PriceBookOddsPort(_book, new AjusteOddsFixo());
        _aceitacao = new BetAcceptanceService(
            _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), _odds,
            new RiskEvaluator(Options.Create(new ParametrosRisco())), _carteira, _relogio,
            Options.Create(new AceiteOpcoes { AtrasoAceiteAoVivoSegundos = 0 }));
        _liquidacao = new LiquidacaoService(_bancoBilhetes.Db, _carteira, _auditoria, externa: _porta);
        // Como o LiquidacaoAutomatica no app: fim de jogo publicado -> LiquidarJogo num ESCOPO NOVO (contexto novo),
        // como em producao: nada de entidade velha rastreada de outra liquidacao (o grade grava em outro escopo).
        _fonte.JogoEncerrado += fim =>
        {
            using var db = _bancoBilhetes.NovoContexto();
            using var carteiraDb = _bancoCarteira.NovoContexto();
            new LiquidacaoService(db, new WalletService(carteiraDb), _auditoria, externa: _porta).LiquidarJogo(fim, _relogio.Agora);
        };
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
    }

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    // ---------- apoio ----------

    private static string EventoJson(string sport, string status, string scores, string home = "Arsenal", string away = "Chelsea",
        long id = Id) => $$$"""
        {"id": {{{id}}}, "home": "{{{home}}}", "away": "{{{away}}}", "date": "2026-12-15T19:45:00Z", "status": "{{{status}}}",
         "sport": {"slug": "{{{sport}}}"}, "league": {"slug": "x"}, "scores": {{{scores}}} }
        """;

    private static OiEvento Evento(string sport, string status, string scores, long id = Id, string home = "Arsenal", string away = "Chelsea")
        => JsonSerializer.Deserialize<OiEvento>(EventoJson(sport, status, scores, home, away, id), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    /// <summary>2o jogo (Liverpool x Everton), so 1x2, ao vivo 0-0.</summary>
    private void SegundoJogoAoVivo()
    {
        _proc.Semear(Evento("football", "live", """{"home":0,"away":0,"periods":{}}""", Id2, "Liverpool", "Everton"), Epl);
        _proc.Processar($$$"""
            {"type":"created","seq":2,"timestamp":{{{Ts}}},"id":"{{{Id2}}}","bookie":"Bet365","markets":[
              {"name":"ML","updatedAt":"2026-12-15T20:30:00Z","odds":[{"home":"2.00","draw":"3.40","away":"3.60"}]}]}
            """);
    }

    private void StatusDe(long id, string status, string scores)
        => _proc.Processar($$$"""{"type":"status","id":"{{{id}}}","timestamp":{{{Ts + 7000}}},"status":"{{{status}}}","scores":{{{scores}}}}""");

    /// <summary>Multipla aceita; selecoes completas ("oi-..:tipo:opcao"). Devolve id e odd total.</summary>
    private (Guid Id, decimal OddTotal) ApostarMultipla(decimal valor, params string[] selecoes)
    {
        var pernas = selecoes.Select(sel =>
        {
            var p = _odds.ObterPrecoAtual(new SelectionId(sel)) ?? throw new InvalidOperationException($"sem preco para {sel}");
            return new BetSelectionInput(new FixtureId(sel.Split(':')[0]), new MarketId(sel[..sel.LastIndexOf(':')]),
                new SelectionId(sel), p.Odd, p.Version);
        }).ToList();
        var r = _aceitacao.Apostar(new BetSlipInput(_cliente, BetType.Multipla, pernas, new Money(valor), $"req-{++_requisicao}"));
        r.Status.Should().Be(PlacementStatus.Aceita, r.Motivo);
        return (r.BetId!.Value.Value, pernas.Aggregate(1m, (a, x) => a * x.OddVista));
    }

    /// <summary>Jogo de futebol ao vivo 0-0 com 1x2, total 2.5, escanteios 9.5 e cartoes (spread -0.5), so Bet365.</summary>
    private void FutebolAoVivo(long seq = 1, long? ts = null)
    {
        _proc.Semear(Evento("football", "live", """{"home":0,"away":0,"periods":{}}"""), Epl);
        _proc.Processar($$$"""
            {"type":"created","seq":{{{seq}}},"timestamp":{{{ts ?? Ts}}},"id":"{{{Id}}}","bookie":"Bet365","markets":[
              {"name":"ML","updatedAt":"2026-12-15T20:30:00Z","odds":[{"home":"1.85","draw":"3.40","away":"4.50"}]},
              {"name":"Totals","updatedAt":"2026-12-15T20:30:00Z","odds":[{"hdp":2.5,"over":"1.90","under":"1.95"}]},
              {"name":"Corners Totals","updatedAt":"2026-12-15T20:30:00Z","odds":[{"hdp":9.5,"over":"1.90","under":"1.90"}]},
              {"name":"Bookings Spread","updatedAt":"2026-12-15T20:30:00Z","odds":[{"hdp":-0.5,"home":"2.00","away":"1.80"}]}
            ]}
            """);
    }

    private void Status(string status, string scores)
        => _proc.Processar($$$"""{"type":"status","id":"{{{Id}}}","timestamp":{{{Ts + 7000}}},"status":"{{{status}}}","scores":{{{scores}}}}""");

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;
    private int Premios() => _bancoCarteira.Db.Lancamentos.Count(x => x.ClientId == _cliente.Value
        && (x.Tipo == LedgerType.Premio || x.Tipo == LedgerType.Liquidacao || x.Tipo == LedgerType.ApostaDevolvida));

    private Bilhete Bilhete(Guid id)
    {
        _bancoBilhetes.Db.ChangeTracker.Clear();
        return _bancoBilhetes.Db.Bilhetes.Include(b => b.Selecoes).Single(b => b.Id == id);
    }

    private (Guid Id, decimal Odd) Apostar(decimal valor, string tipoEOpcao)
    {
        var sel = $"{Jogo}:{tipoEOpcao}";
        var mercado = sel[..sel.LastIndexOf(':')];
        var preco = _odds.ObterPrecoAtual(new SelectionId(sel)) ?? throw new InvalidOperationException($"sem preco para {sel}");
        var r = _aceitacao.Apostar(new BetSlipInput(_cliente, BetType.Simples,
            [new BetSelectionInput(new FixtureId(Jogo), new MarketId(mercado), new SelectionId(sel), preco.Odd, preco.Version)],
            new Money(valor), $"req-{++_requisicao}"));
        r.Status.Should().Be(PlacementStatus.Aceita, r.Motivo);
        return (r.BetId!.Value.Value, preco.Odd);
    }

    private LiquidacaoExterna Job()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => _bancoBilhetes.NovoContexto());
        services.AddScoped(_ => _bancoCarteira.NovoContexto());
        services.AddScoped<IWalletService>(sp => new WalletService(sp.GetRequiredService<CarteiraDbContext>()));
        services.AddSingleton<IRegistroAuditoria>(_auditoria);
        services.AddSingleton<TravaLiquidacao>();
        services.AddSingleton<ILiquidacaoExternaPort>(_porta);
        services.AddScoped<LiquidacaoService>();
        var sp = services.BuildServiceProvider();
        return new LiquidacaoExterna(sp.GetRequiredService<IServiceScopeFactory>(), _relogio, NullLogger<LiquidacaoExterna>.Instance);
    }

    // ========== D) resultado real -> liquidacao ==========

    [Fact]
    public void Futebol_status_settled_vira_JogoEncerrado_pelo_ft_e_liquida_os_mercados_de_placar()
    {
        FutebolAoVivo();
        var (casa, oddCasa) = Apostar(100m, "1x2:casa");
        var (mais, oddMais) = Apostar(50m, "total_gols_2.5:mais");
        Saldo().Should().Be(350m);

        Status("settled", """{"home":2,"away":1,"periods":{"p1":{"home":1,"away":0},"p2":{"home":1,"away":1},"ft":{"home":2,"away":1}}}""");

        Bilhete(casa).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(mais).Status.Should().Be(StatusBilhete.Ganho);
        Saldo().Should().Be(350m + Math.Round(100m * oddCasa, 2) + Math.Round(50m * oddMais, 2));
        var r = _bancoBilhetes.Db.ResultadosJogo.Single(x => x.JogoId == Jogo);
        (r.PlacarCasa, r.PlacarFora, r.Status).Should().Be((2, 1, StatusEncerramento.Encerrado));
        _book.Listar().Should().NotContain(j => j.Jogo.Id == new FixtureId(Jogo), "o jogo sai do book no fim");
    }

    [Fact]
    public void Futebol_com_prorrogacao_liquida_pelos_90_minutos_ft_nunca_pelo_placar_com_ot()
    {
        FutebolAoVivo();
        var (empate, _) = Apostar(100m, "1x2:empate");
        var (casa, _) = Apostar(100m, "1x2:casa");

        // Top-level inclui a prorrogacao (2-1); ft = 90 min (1-1); ap = penaltis (nunca contam).
        Status("settled", """{"home":2,"away":1,"periods":{"ft":{"home":1,"away":1},"ot":{"home":1,"away":0},"ap":{"home":4,"away":3}}}""");

        Bilhete(empate).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(casa).Status.Should().Be(StatusBilhete.Perdido);
    }

    [Fact]
    public void Placar_incompleto_no_settled_nao_liquida_e_suspende_o_jogo()
    {
        FutebolAoVivo();
        var (id, _) = Apostar(100m, "1x2:casa");

        Status("settled", """{"home":2,"away":1,"periods":{"ot":{"home":1,"away":0}}}"""); // ha ot mas nao ft: ambiguo

        Bilhete(id).Status.Should().Be(StatusBilhete.Aberto);
        _bancoBilhetes.Db.ResultadosJogo.Should().BeEmpty();
        _book.MercadoAberto(new MarketId($"{Jogo}:1x2")).Should().BeFalse();
    }

    [Fact]
    public void Tenis_liquida_pelos_sets_com_games_dos_periods()
    {
        _proc.Semear(Evento("tennis", "live", """{"home":1,"away":1,"periods":{}}"""), Atp);
        _proc.Processar($$$"""
            {"type":"created","seq":1,"timestamp":{{{Ts}}},"id":"{{{Id}}}","bookie":"Bet365","markets":[
              {"name":"ML","updatedAt":"2026-12-15T20:30:00Z","odds":[{"home":"1.60","away":"2.40"}]}]}
            """);
        var (id, odd) = Apostar(100m, $"{DuplaChance.Ingestao.TheOddsApi.TheOddsApiMapeador.TipoVencedorTenis}:casa");

        Status("settled", """{"home":2,"away":1,"periods":{"p1":{"home":6,"away":4},"p2":{"home":3,"away":6},"p3":{"home":7,"away":6}}}""");

        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(id).ValorPago.Should().Be(Math.Round(100m * odd, 2));
        var r = _bancoBilhetes.Db.ResultadosJogo.Single(x => x.JogoId == Jogo);
        (r.SetsCasa, r.SetsFora, r.PlacarCasa, r.PlacarFora).Should().Be((2, 1, 16, 16));
    }

    /// <summary>Jogo de tenis ao vivo com Vencedor e Total de games 22.5 (Bet365).</summary>
    private void TenisAoVivo(LigaResolvida liga)
    {
        _proc.Semear(Evento("tennis", "live", """{"home":0,"away":0,"periods":{}}"""), liga);
        _proc.Processar($$$"""
            {"type":"created","seq":1,"timestamp":{{{Ts}}},"id":"{{{Id}}}","bookie":"Bet365","markets":[
              {"name":"ML","updatedAt":"2026-12-15T20:30:00Z","odds":[{"home":"1.60","away":"2.40"}]},
              {"name":"Totals (Games)","updatedAt":"2026-12-15T20:30:00Z","odds":[{"hdp":22.5,"over":"1.90","under":"1.90"}]}]}
            """);
    }

    private static string Vencedor => DuplaChance.Ingestao.TheOddsApi.TheOddsApiMapeador.TipoVencedorTenis;

    [Fact]
    public void Desistencia_quando_o_feed_credita_a_partida_vencedor_automatico_e_games_devolvidos()
    {
        TenisAoVivo(Atp);
        var (casa, odd) = Apostar(100m, $"{Vencedor}:casa");
        var (fora, _) = Apostar(50m, $"{Vencedor}:fora");
        var (games, _) = Apostar(40m, "total_games_22.5:mais");

        // Retirement no 2o set: sets do feed 2-0 (a partida creditada ao mandante), mas p2 aberto (4-2).
        Status("settled", """{"home":2,"away":0,"periods":{"p1":{"home":6,"away":3},"p2":{"home":4,"away":2}}}""");

        Bilhete(casa).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(casa).ValorPago.Should().Be(Math.Round(100m * odd, 2));
        Bilhete(fora).Status.Should().Be(StatusBilhete.Perdido);
        Bilhete(games).Status.Should().Be(StatusBilhete.Devolvido, "games devolvidos na desistencia");
        var r = _bancoBilhetes.Db.ResultadosJogo.Single();
        (r.Status, r.VencedorDesistencia, r.SetsCasa, r.SetsFora).Should().Be((StatusEncerramento.Desistencia, "casa", 1, 0));
        _auditoria.Eventos.Should().NotContain(e => e.Acao == AcaoAuditoria.LiquidacaoPendenteManual);
    }

    [Fact]
    public void Desistencia_sem_o_feed_dizer_quem_avanca_vai_ao_gerente_so_no_vencedor()
    {
        TenisAoVivo(Atp);
        var (casa, _) = Apostar(100m, $"{Vencedor}:casa");
        var (games, _) = Apostar(40m, "total_games_22.5:menos");

        // Sets 1-0 (so o fechado), p2 aberto: desistencia, mas o feed nao diz quem avancou.
        Status("settled", """{"home":1,"away":0,"periods":{"p1":{"home":6,"away":3},"p2":{"home":1,"away":2}}}""");

        Bilhete(games).Status.Should().Be(StatusBilhete.Devolvido);
        var sel = Bilhete(casa).Selecoes.Single();
        (Bilhete(casa).Status, sel.AguardandoManual).Should().Be((StatusBilhete.Aberto, true));
        _auditoria.Eventos.Should().ContainSingle(e => e.Acao == AcaoAuditoria.LiquidacaoPendenteManual && e.BilheteId == casa);
    }

    [Fact]
    public void Walkover_sem_set_jogado_devolve_tudo()
    {
        TenisAoVivo(Atp);
        var (casa, _) = Apostar(100m, $"{Vencedor}:casa");
        Status("settled", """{"home":0,"away":0,"periods":{}}""");
        Bilhete(casa).Status.Should().Be(StatusBilhete.Devolvido);
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Grand_slam_e_melhor_de_5_e_2_a_1_entre_sets_nao_e_vitoria()
    {
        TenisAoVivo(Slam);
        var (casa, _) = Apostar(100m, $"{Vencedor}:casa");

        // Desistencia entre o 3o e o 4o set: 2-1 com todos os sets fechados NAO fecha um melhor de 5.
        Status("settled", """{"home":2,"away":1,"periods":{"p1":{"home":6,"away":3},"p2":{"home":3,"away":6},"p3":{"home":7,"away":6}}}""");

        _bancoBilhetes.Db.ResultadosJogo.Single().Status.Should().Be(StatusEncerramento.Desistencia);
        Bilhete(casa).Selecoes.Single().AguardandoManual.Should().BeTrue("o feed nao creditou a partida a ninguem");
    }

    [Theory]
    [InlineData("""{"home":2,"away":0,"periods":{"p1":{"home":6,"away":3},"p2":{"home":7,"away":5}}}""", "Encerrado", null)]
    [InlineData("""{"home":1,"away":0,"periods":{"p1":{"home":3,"away":2},"p2":{"home":6,"away":3}}}""", null, null)] // set do meio aberto
    [InlineData("""{"home":0,"away":0,"periods":{"p1":{"home":6,"away":3}}}""", null, null)]                         // sets nao batem com os pN
    [InlineData("""{"home":null,"away":null}""", null, null)]                                                         // settled sem resultado
    [InlineData("""{"home":0,"away":2,"periods":{"p1":{"home":2,"away":6},"p2":{"home":0,"away":1}}}""", "Desistencia", "fora")]
    public void Leitura_do_placar_de_tenis(string scores, string? status, string? avanca)
    {
        var ev = Evento("tennis", "settled", scores);
        var fim = ResultadoOddsApiIo.Encerramento(new FixtureId(Jogo), Esportes.Tenis, "settled", ev.Scores, Agora, melhorDe: 3);
        fim?.Status.ToString().Should().Be(status);
        if (status is null) fim.Should().BeNull();
        fim?.VencedorDesistencia.Should().Be(avanca);
    }

    [Fact]
    public void Cancelado_devolve_o_stake_de_tudo()
    {
        FutebolAoVivo();
        var (a, _) = Apostar(100m, "1x2:casa");
        var (b, _) = Apostar(40m, "escanteios_total_9.5:mais");

        Status("cancelled", """{"home":0,"away":0,"periods":{}}""");

        Bilhete(a).Status.Should().Be(StatusBilhete.Devolvido);
        Bilhete(b).Status.Should().Be(StatusBilhete.Devolvido, "jogo cancelado anula ate a cauda longa, sem perguntar ao grade");
        Saldo().Should().Be(500m);
        _bancoBilhetes.Db.ResultadosJogo.Single().Status.Should().Be(StatusEncerramento.Cancelado);
    }

    [Fact]
    public void Settled_repetido_e_a_reconciliacao_nao_pagam_duas_vezes()
    {
        FutebolAoVivo();
        var (id, odd) = Apostar(100m, "1x2:casa");
        const string placar = """{"home":2,"away":0,"periods":{"ft":{"home":2,"away":0}}}""";

        Status("settled", placar);
        Status("settled", placar); // reenvio do canal status depois de reconectar
        _liquidacao.Reconciliar(_relogio.Agora).Should().BeEmpty();
        _liquidacao.LiquidarJogo(new JogoEncerrado(new FixtureId(Jogo), 0, 3, StatusEncerramento.Encerrado), _relogio.Agora);

        Premios().Should().Be(1);
        Saldo().Should().Be(400m + Math.Round(100m * odd, 2));
        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
    }

    [Fact]
    public void Evento_perdido_e_liquidado_pela_reconciliacao_a_partir_do_resultado_gravado()
    {
        FutebolAoVivo();
        var (id, _) = Apostar(100m, "1x2:fora");
        var fim = ResultadoOddsApiIo.Encerramento(new FixtureId(Jogo), Esportes.Futebol, "settled",
            Evento("football", "settled", """{"home":0,"away":1,"periods":{"ft":{"home":0,"away":1}}}""").Scores, Agora)!;
        _liquidacao.RegistrarResultado(fim, Agora); // gravado; o evento em memoria "se perdeu"

        _liquidacao.Reconciliar(Agora).Should().ContainSingle();
        _liquidacao.Reconciliar(Agora).Should().BeEmpty();
        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Premios().Should().Be(1);
    }

    // ========== E) cauda longa pelo /settlements/grade ==========

    [Fact]
    public async Task Ponta_a_ponta_odds_WS_placar_real_liquidacao_interna_e_escanteio_pelo_grade()
    {
        // 1) odds ao vivo pelo WS (Bet365 so = varejo; escanteios com a margem exotica 12% + 2).
        FutebolAoVivo();
        var familia = FamiliasMercado.DoTipo("escanteios_total_9.5");
        familia.Should().Be(FamiliaMercado.Escanteios);
        _book.ObterPreco(new SelectionId($"{Jogo}:escanteios_total_9.5:mais"))!.Odd
            .Should().Be(Precificador.OddComMargem(0.5m, 0.14m));

        var (resultado, oddResultado) = Apostar(100m, "1x2:casa");
        var (escanteio, oddEscanteio) = Apostar(50m, "escanteios_total_9.5:mais");

        // 2) placar real: gol suspende, o fim chega pelo canal status.
        _proc.Processar($$$$"""{"type":"score","id":"{{{{Id}}}}","timestamp":{{{{Ts + 60}}}},"scores":{"home":1,"away":0,"periods":{}}}""");
        _book.MercadoAberto(new MarketId($"{Jogo}:1x2")).Should().BeFalse();
        Status("settled", """{"home":1,"away":0,"periods":{"ft":{"home":1,"away":0}}}""");

        // 3) placar -> motor interno: 1x2 pago na hora. Escanteio: retido para o grade, SEM alerta ao gerente.
        Bilhete(resultado).Status.Should().Be(StatusBilhete.Ganho);
        var sel = Bilhete(escanteio).Selecoes.Single();
        (sel.AguardandoManual, sel.Resultado).Should().Be((true, (SettlementResult?)null));
        _auditoria.Eventos.Should().NotContain(e => e.Acao == AcaoAuditoria.LiquidacaoPendenteManual);

        // 4) grade: estatistica ainda nao chegou (pending/awaiting_stats, nao final) -> nada muda.
        var job = Job();
        _grade.Responder = _ => ("pending", "awaiting_stats", false);
        (await job.PassoAsync(default)).Should().Be(1);
        var enviado = _grade.Corpos.Single().GetProperty("selections")[0];
        enviado.GetProperty("eventId").GetInt64().Should().Be(Id);
        enviado.GetProperty("market").GetString().Should().Be("Corners Totals");
        enviado.GetProperty("side").GetString().Should().Be("over");
        enviado.GetProperty("hdp").GetDecimal().Should().Be(9.5m);
        Bilhete(escanteio).Status.Should().Be(StatusBilhete.Aberto);

        // Reenvio no maximo 1x/min por selecao.
        _relogio.Agora = Agora.AddSeconds(30);
        (await job.PassoAsync(default)).Should().Be(0);
        _grade.Corpos.Should().HaveCount(1);

        // 5) chegou: won -> pago com premio:{bilhete}, auditado como liquidacao do Sistema, com a fonte.
        _relogio.Agora = Agora.AddMinutes(2);
        _grade.Responder = _ => ("won", null, true);
        (await job.PassoAsync(default)).Should().Be(1);

        Bilhete(escanteio).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(escanteio).ValorPago.Should().Be(Math.Round(50m * oddEscanteio, 2));
        Saldo().Should().Be(350m + Math.Round(100m * oddResultado, 2) + Math.Round(50m * oddEscanteio, 2));
        _bancoCarteira.Db.Lancamentos.Count(l => l.IdempotencyKey == $"premio:{escanteio}").Should().Be(1);
        _auditoria.Eventos.Should().Contain(e => e.Acao == AcaoAuditoria.BilheteLiquidado && e.BilheteId == escanteio
            && e.Detalhes["fonte"] == LiquidacaoExterna.Fonte && e.Ator == Ator.Sistema);

        // Selecao final nao e mais enviada.
        _relogio.Agora = Agora.AddMinutes(10);
        (await job.PassoAsync(default)).Should().Be(0);
    }

    public static TheoryData<string, StatusBilhete, decimal> Vereditos => new()
    {
        { "won", StatusBilhete.Ganho, 50m * 2.00m },
        { "lost", StatusBilhete.Perdido, 0m },
        { "void", StatusBilhete.Devolvido, 50m },
        { "half_won", StatusBilhete.Ganho, 25m * 2.00m + 25m },
        { "half_lost", StatusBilhete.Perdido, 25m },
    };

    [Theory]
    [MemberData(nameof(Vereditos))]
    public async Task Vereditos_do_grade_viram_resultado_e_retorno(string veredito, StatusBilhete status, decimal retornoComOdd2)
    {
        FutebolAoVivo();
        var (id, odd) = Apostar(50m, "cartoes_handicap_-0.5:casa");
        Status("settled", """{"home":0,"away":0,"periods":{"ft":{"home":0,"away":0}}}""");
        _grade.Responder = _ => (veredito, veredito == "void" ? "push" : null, true);

        await Job().PassoAsync(default);

        var corpo = _grade.Corpos.Single().GetProperty("selections")[0];
        (corpo.GetProperty("market").GetString(), corpo.GetProperty("side").GetString(), corpo.GetProperty("hdp").GetDecimal())
            .Should().Be(("Bookings Spread", "home", -0.5m));
        var b = Bilhete(id);
        b.Status.Should().Be(status);
        // Retorno para a odd travada (a tabela esta em odd 2.00; escala para a odd real).
        var esperado = veredito switch
        {
            "won" => Math.Round(50m * odd, 2),
            "half_won" => Math.Round(50m * (odd + 1m) / 2m, 2),
            _ => retornoComOdd2,
        };
        b.ValorPago.Should().Be(esperado);
        Saldo().Should().Be(450m + esperado);
    }

    [Fact]
    public async Task Ingradavel_final_vai_ao_gerente_uma_vez_e_nao_final_segue_perguntando()
    {
        FutebolAoVivo();
        var (a, _) = Apostar(20m, "escanteios_total_9.5:mais");
        var (b, _) = Apostar(20m, "escanteios_total_9.5:menos");
        Status("settled", """{"home":0,"away":0,"periods":{"ft":{"home":0,"away":0}}}""");
        var selA = Bilhete(a).Selecoes.Single().Id.ToString();
        _grade.Responder = r => r == selA ? ("ungradeable", "stats_unavailable", true) : ("ungradeable", "stats_unavailable", false);
        var job = Job();

        await job.PassoAsync(default);

        var alerta = _auditoria.Eventos.Single(e => e.Acao == AcaoAuditoria.LiquidacaoPendenteManual);
        alerta.BilheteId.Should().Be(a);
        alerta.Detalhes["motivo"].Should().Contain("stats_unavailable");
        Bilhete(a).Status.Should().Be(StatusBilhete.Aberto);

        _relogio.Agora = Agora.AddMinutes(2);
        await job.PassoAsync(default);
        _grade.Corpos.Last().GetProperty("selections").GetArrayLength().Should().Be(1, "so a nao final e reenviada");
        _auditoria.Eventos.Count(e => e.Acao == AcaoAuditoria.LiquidacaoPendenteManual).Should().Be(1);
        Bilhete(b).Status.Should().Be(StatusBilhete.Aberto);
    }

    [Fact]
    public void Aplicar_o_mesmo_veredito_duas_vezes_nao_credita_de_novo()
    {
        FutebolAoVivo();
        var (id, _) = Apostar(50m, "escanteios_total_9.5:mais");
        Status("settled", """{"home":0,"away":0,"periods":{"ft":{"home":0,"away":0}}}""");
        var sel = Bilhete(id).Selecoes.Single().Id;

        _liquidacao.AplicarResultadosExternos(new Dictionary<long, SettlementResult> { [sel] = SettlementResult.Won }, "teste", Agora)
            .Should().ContainSingle();
        _liquidacao.AplicarResultadosExternos(new Dictionary<long, SettlementResult> { [sel] = SettlementResult.Lost }, "teste", Agora)
            .Should().BeEmpty();

        Premios().Should().Be(1);
        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
    }

    [Fact]
    public void Sem_porta_externa_a_cauda_longa_continua_indo_ao_gerente()
    {
        FutebolAoVivo();
        var (id, _) = Apostar(20m, "escanteios_total_9.5:mais");
        var semPorta = new LiquidacaoService(_bancoBilhetes.Db, _carteira, _auditoria);

        semPorta.LiquidarJogo(new JogoEncerrado(new FixtureId(Jogo), 1, 0, StatusEncerramento.Encerrado), Agora);

        Bilhete(id).Selecoes.Single().AguardandoManual.Should().BeTrue();
        _auditoria.Eventos.Should().ContainSingle(e => e.Acao == AcaoAuditoria.LiquidacaoPendenteManual);
    }

    [Theory]
    [InlineData("1x2", false)]
    [InlineData("dupla_chance", false)]
    [InlineData("ambas_marcam", false)]
    [InlineData("total_gols_2.5", false)]
    [InlineData("handicap_-1.0", false)]
    [InlineData("vencedor", false)]
    [InlineData("escanteios_total_9.5", true)]
    [InlineData("escanteios_handicap_-1.5", true)]
    [InlineData("cartoes_total_4.5", true)]
    [InlineData("cartoes_handicap_+0.5", true)]
    [InlineData("prop_lebron-james-points_25.5", false)] // Props desligado por padrao
    public void Mercados_de_placar_ficam_no_motor_interno(string tipo, bool externo)
        => _porta.Atende(Jogo, tipo).Should().Be(externo);

    [Fact]
    public void Porta_nao_atende_jogo_de_outra_fonte_nem_com_LiquidacaoExterna_desligada()
    {
        _porta.Atende("fla-cor", "escanteios_total_9.5").Should().BeFalse();
        _opcoes.LiquidacaoExterna = false;
        _porta.Atende(Jogo, "escanteios_total_9.5").Should().BeFalse();
    }

    [Theory]
    [InlineData("escanteios_handicap_-1.5", "fora", "Corners Spread", "away", -1.5)]
    [InlineData("escanteios_total_10.5", "menos", "Corners Totals", "under", 10.5)]
    [InlineData("cartoes_total_4.5", "mais", "Bookings Totals", "over", 4.5)]
    [InlineData("cartoes_handicap_+1.0", "casa", "Bookings Spread", "home", 1.0)]
    public void Pedido_do_grade_usa_os_nomes_e_lados_da_doc(string tipo, string opcao, string market, string side, double hdp)
    {
        var p = _porta.Pedido(new SelecaoGradeExterna("7", Jogo, tipo, opcao))!;
        (p.EventId, p.Market, p.Side, p.Hdp, p.Label).Should().Be((Id, market, side, (decimal?)(decimal)hdp, (string?)null));
    }

    [Fact]
    public void Props_seguem_desligados_no_codigo_e_no_appsettings_ate_validar_o_formato_real()
    {
        new OddsApiIoOpcoes().Props.Should().BeFalse();
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "DuplaChance.Api", "appsettings.json"))) dir = dir.Parent;
        var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "src", "DuplaChance.Api", "appsettings.json")));
        json.RootElement.GetProperty("Feed").GetProperty("OddsApiIo").GetProperty("Props").GetBoolean().Should().BeFalse();
        new OddsApiIoOpcoes().MercadosAtivos().Values.Should().NotContain(v => v.Contains("Player Props"));
    }

    [Fact]
    public void Props_exigem_a_flag_e_o_label_servido()
    {
        var s = new SelecaoGradeExterna("9", Jogo, "prop_lebron-james-points_25.5", "mais", "LeBron James (Points)");
        _porta.Pedido(s).Should().BeNull("Props=false por padrao");
        _opcoes.Props = true;
        var p = _porta.Pedido(s)!;
        (p.Market, p.Side, p.Hdp, p.Label).Should().Be(("Player Props", "over", 25.5m, "LeBron James (Points)"));
        _porta.Pedido(s with { NomeMercado = null }).Should().BeNull();
    }

    [Fact]
    public async Task Grade_quebra_em_lotes_de_50_e_a_chave_vai_so_na_query()
    {
        _grade.Responder = _ => ("pending", "awaiting_stats", false);
        var selecoes = Enumerable.Range(1, 60)
            .Select(i => new SelecaoGradeExterna(i.ToString(), Jogo, "escanteios_total_9.5", "mais")).ToList();

        var r = await _porta.GradarAsync(selecoes, default);

        r.Should().HaveCount(60).And.OnlyContain(g => !g.Final && g.Resultado == null);
        _grade.Corpos.Select(c => c.GetProperty("selections").GetArrayLength()).Should().Equal(50, 10);
        _grade.Queries.Should().OnlyContain(q => q == $"?apiKey={Chave}");
        _grade.Corpos.Should().OnlyContain(c => !c.GetRawText().Contains(Chave));
    }

    [Theory]
    [InlineData("won", SettlementResult.Won, true, false)]
    [InlineData("half_lost", SettlementResult.HalfLost, true, false)]
    [InlineData("pending", null, false, false)]
    [InlineData("ungradeable", null, true, true)]
    public void Conversao_do_veredito(string result, SettlementResult? esperado, bool final, bool ingradavel)
    {
        var g = LiquidacaoExternaOddsApiIo.Converter("1", new OiGrade("1", Id, result, null, Final: final));
        (g.Resultado, g.Final, g.Ingradavel).Should().Be((esperado, final, ingradavel));
    }

    // ========== Fontes mistas: perna de placar (interno) + perna de escanteio (grade) ==========

    private const string Escanteio = Jogo + ":escanteios_total_9.5:mais";
    private const string Resultado2 = Jogo2 + ":1x2:casa";
    private const string FtZero = """{"home":0,"away":0,"periods":{"ft":{"home":0,"away":0}}}""";

    [Fact]
    public async Task Mista_perde_cedo_pela_perna_interna_com_a_externa_ainda_pendente()
    {
        FutebolAoVivo(); SegundoJogoAoVivo();
        var (id, _) = ApostarMultipla(100m, Escanteio, Resultado2);

        StatusDe(Id2, "settled", """{"home":0,"away":1,"periods":{"ft":{"home":0,"away":1}}}"""); // perna interna perde

        Bilhete(id).Status.Should().Be(StatusBilhete.Perdido, "qualquer perna perdida fecha o bilhete na hora");
        Bilhete(id).Selecoes.Single(s => s.SelectionId == Escanteio).Resultado.Should().BeNull("a externa nem terminou");

        // A externa chega depois (ganha): so grava a perna; nada a pagar, sem alerta.
        Status("settled", FtZero);
        _grade.Responder = _ => ("won", null, true);
        await Job().PassoAsync(default);
        Bilhete(id).Status.Should().Be(StatusBilhete.Perdido);
        Bilhete(id).Selecoes.Single(s => s.SelectionId == Escanteio).Resultado.Should().Be(SettlementResult.Won);
        Premios().Should().Be(0);
        Saldo().Should().Be(400m);
    }

    [Fact]
    public async Task Mista_perde_cedo_pela_perna_externa_com_a_interna_ainda_em_jogo()
    {
        FutebolAoVivo(); SegundoJogoAoVivo();
        var (id, _) = ApostarMultipla(100m, Escanteio, Resultado2);
        Status("settled", FtZero);
        _grade.Responder = _ => ("lost", null, true);

        await Job().PassoAsync(default);

        Bilhete(id).Status.Should().Be(StatusBilhete.Perdido);
        StatusDe(Id2, "settled", """{"home":3,"away":0,"periods":{"ft":{"home":3,"away":0}}}""");
        Bilhete(id).Status.Should().Be(StatusBilhete.Perdido);
        Premios().Should().Be(0);
    }

    [Theory]
    [InlineData(true)]  // interna termina primeiro: o motor interno NAO fecha (externa pendente)
    [InlineData(false)] // externa decide primeiro: o grade NAO fecha (interna em jogo)
    public async Task Mista_ganha_tudo_so_paga_com_as_duas_fontes_finais_e_uma_vez(bool internaPrimeiro)
    {
        FutebolAoVivo(); SegundoJogoAoVivo();
        var (id, oddTotal) = ApostarMultipla(100m, Escanteio, Resultado2);
        _grade.Responder = _ => ("won", null, true);
        var job = Job();
        const string vitoria2 = """{"home":2,"away":0,"periods":{"ft":{"home":2,"away":0}}}""";

        Status("settled", FtZero); // jogo do escanteio termina (o placar nao decide a perna)
        if (internaPrimeiro)
        {
            StatusDe(Id2, "settled", vitoria2);
            Bilhete(id).Status.Should().Be(StatusBilhete.Aberto, "perna externa pendente");
            await job.PassoAsync(default);
        }
        else
        {
            await job.PassoAsync(default);
            Bilhete(id).Status.Should().Be(StatusBilhete.Aberto, "perna interna ainda em jogo");
            StatusDe(Id2, "settled", vitoria2);
        }

        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(id).ValorPago.Should().Be(Math.Round(100m * oddTotal, 2));

        // Tudo de novo (evento repetido, varredura, grade): nada a mais.
        StatusDe(Id2, "settled", vitoria2);
        _liquidacao.Reconciliar(_relogio.Agora).Should().BeEmpty();
        _liquidacao.AplicarResultadosExternos(new Dictionary<long, SettlementResult>
            { [Bilhete(id).Selecoes.Single(s => s.SelectionId == Escanteio).Id] = SettlementResult.Won }, "teste", _relogio.Agora);
        Premios().Should().Be(1);
        _bancoCarteira.Db.Lancamentos.Count(l => l.IdempotencyKey == $"premio:{id}").Should().Be(1);
        Saldo().Should().Be(400m + Math.Round(100m * oddTotal, 2));
    }

    [Fact]
    public async Task Mista_com_perna_externa_anulada_paga_so_a_interna()
    {
        FutebolAoVivo(); SegundoJogoAoVivo();
        var (id, _) = ApostarMultipla(100m, Escanteio, Resultado2);
        var oddInterna = Bilhete(id).Selecoes.Single(s => s.SelectionId == Resultado2).Odd;
        Status("settled", FtZero);
        _grade.Responder = _ => ("void", "push", true);

        await Job().PassoAsync(default);
        Bilhete(id).Status.Should().Be(StatusBilhete.Aberto);
        StatusDe(Id2, "settled", """{"home":1,"away":0,"periods":{"ft":{"home":1,"away":0}}}""");

        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(id).ValorPago.Should().Be(Math.Round(100m * oddInterna, 2), "perna anulada multiplica por 1");
        Premios().Should().Be(1);
    }

    [Fact]
    public async Task Mista_com_as_duas_pernas_anuladas_devolve_o_stake()
    {
        FutebolAoVivo(); SegundoJogoAoVivo();
        var (id, _) = ApostarMultipla(100m, Escanteio, Resultado2);
        Status("settled", FtZero);
        _grade.Responder = _ => ("void", "event_cancelled", true);
        await Job().PassoAsync(default);
        StatusDe(Id2, "cancelled", """{"home":0,"away":0}""");

        Bilhete(id).Status.Should().Be(StatusBilhete.Devolvido);
        Saldo().Should().Be(500m);
        _bancoCarteira.Db.Lancamentos.Count(l => l.IdempotencyKey == $"premio:{id}" && l.Tipo == LedgerType.ApostaDevolvida).Should().Be(1);
    }

    [Fact]
    public void Multipla_padrao_com_duas_selecoes_do_mesmo_jogo_e_bloqueada_com_mensagem_clara()
    {
        FutebolAoVivo();
        var sel = new[] { $"{Jogo}:1x2:casa", $"{Jogo}:escanteios_total_9.5:mais" };
        var pernas = sel.Select(x =>
        {
            var p = _odds.ObterPrecoAtual(new SelectionId(x))!;
            return new BetSelectionInput(new FixtureId(Jogo), new MarketId(x[..x.LastIndexOf(':')]), new SelectionId(x), p.Odd, p.Version);
        }).ToList();

        var r = _aceitacao.Apostar(new BetSlipInput(_cliente, BetType.Multipla, pernas, new Money(10m), "req-mesmo-jogo"));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be("múltipla aceita uma seleção por jogo: Arsenal x Chelsea tem 2 seleções no bilhete. "
            + "Remova uma ou aposte em simples (combinar seleções do mesmo jogo será o Criar Aposta).");
        Saldo().Should().Be(500m);
    }

    // ========== Persistencia do controle do grade (reinicio) ==========

    [Fact]
    public async Task Reinicio_nao_reenvia_antes_de_1_min_nem_perde_o_reenvio()
    {
        FutebolAoVivo();
        var (id, _) = Apostar(20m, "escanteios_total_9.5:mais");
        Status("settled", FtZero);
        _grade.Responder = _ => ("pending", "awaiting_stats", false);

        (await Job().PassoAsync(default)).Should().Be(1);
        Bilhete(id).Selecoes.Single().GradeEnviadoEm.Should().Be(Agora, "gravado no banco");

        // "Reinicio": job novo (sem memoria). 30 s depois: nao reenvia.
        _relogio.Agora = Agora.AddSeconds(30);
        (await Job().PassoAsync(default)).Should().Be(0);
        // 61 s depois do envio: reenvia (nada perdido).
        _relogio.Agora = Agora.AddSeconds(61);
        (await Job().PassoAsync(default)).Should().Be(1);
        _grade.Corpos.Should().HaveCount(2);
    }

    [Fact]
    public async Task Reinicio_nao_gera_segundo_alerta_ao_gerente()
    {
        FutebolAoVivo();
        var (id, _) = Apostar(20m, "escanteios_total_9.5:mais");
        Status("settled", FtZero);
        _grade.Responder = _ => ("ungradeable", "stats_unavailable", true);

        await Job().PassoAsync(default);
        Bilhete(id).Selecoes.Single().EncaminhadaAoGerenteEm.Should().NotBeNull();

        _relogio.Agora = Agora.AddMinutes(5);
        (await Job().PassoAsync(default)).Should().Be(0, "entregue ao gerente: nao volta ao grade");
        _liquidacao.EncaminharAoGerente(Bilhete(id).Selecoes.Single().Id, "de novo", _relogio.Agora);
        _auditoria.Eventos.Count(e => e.Acao == AcaoAuditoria.LiquidacaoPendenteManual).Should().Be(1);
        _grade.Corpos.Should().HaveCount(1);
    }

    // ---------- mapeamento da cauda longa ----------

    [Fact]
    public void Escanteios_e_cartoes_so_sao_ofertados_com_LiquidacaoExterna()
    {
        FutebolAoVivo();
        var tipos = _book.Listar().Single().Mercados.Select(m => m.Mercado.Tipo).ToList();
        tipos.Should().Contain(["escanteios_total_9.5", "cartoes_handicap_-0.5"]);

        var semExterna = new OddsApiIoOpcoes { ApiKey = Chave, LiquidacaoExterna = false };
        var book = new PriceBook(_relogio);
        var proc = new ProcessadorAoVivo(book, new FonteResultados(), new Precificador(Options.Create(new PrecificacaoOpcoes())),
            semExterna, _relogio, NullLogger.Instance);
        proc.Semear(Evento("football", "live", """{"home":0,"away":0,"periods":{}}"""), Epl);
        proc.Processar($$$"""
            {"type":"created","seq":1,"timestamp":{{{Ts}}},"id":"{{{Id}}}","bookie":"Bet365","markets":[
              {"name":"ML","updatedAt":"2026-12-15T20:30:00Z","odds":[{"home":"1.85","draw":"3.40","away":"4.50"}]},
              {"name":"Corners Totals","updatedAt":"2026-12-15T20:30:00Z","odds":[{"hdp":9.5,"over":"1.90","under":"1.90"}]}]}
            """);
        book.Listar().Single().Mercados.Select(m => m.Mercado.Tipo).Should().Equal("1x2", "dupla_chance", "empate_anula"); // DC e empate anula derivados do 1x2
        semExterna.MercadosAtivos()[SportsOddsApiIo.Futebol].Should().NotContain("Corners");
    }

    [Fact]
    public void Escanteio_ao_vivo_rest_of_match_sai_porque_nao_ha_contagem_para_converter()
    {
        _proc.Semear(Evento("football", "live", """{"home":1,"away":0,"periods":{}}"""), Epl);
        _proc.Processar($$$"""
            {"type":"created","seq":1,"timestamp":{{{Ts}}},"id":"{{{Id}}}","bookie":"Bet365","markets":[
              {"name":"ML","updatedAt":"2026-12-15T20:30:00Z","odds":[{"home":"1.85","draw":"3.40","away":"4.50"}]},
              {"name":"Corners Spread","updatedAt":"2026-12-15T20:30:00Z","odds":[{"hdp":0,"home":"1.90","away":"1.90","basis":"rest_of_match"}]}]}
            """);
        _book.Listar().Single().Mercados.Select(m => m.Mercado.Tipo).Should().NotContain(t => t.StartsWith("escanteios_"));
    }

    [Fact]
    public void Props_desligados_por_padrao_e_com_a_flag_viram_mercado_com_o_label_exato()
    {
        var nba = new LigaResolvida("usa-nba", "basketball_nba", "NBA", "EUA", "nba");
        const string mercados = """
            {"name":"ML","updatedAt":"2026-12-15T20:30:00Z","odds":[{"home":"1.70","away":"2.20"}]},
            {"name":"Player Props","updatedAt":"2026-12-15T20:30:00Z","odds":[{"label":"LeBron James (Points)","hdp":25.5,"over":"1.87","under":"1.93"}]}
            """;
        string Msg() => $$$"""{"type":"created","seq":1,"timestamp":{{{Ts}}},"id":"{{{Id}}}","bookie":"Bet365","markets":[{{{mercados}}}]}""";

        _proc.Semear(Evento("basketball", "live", """{"home":50,"away":48,"periods":{}}"""), nba);
        _proc.Processar(Msg());
        _book.Listar().Single().Mercados.Should().NotContain(m => m.Mercado.Tipo.StartsWith("prop_"));
        _opcoes.MercadosAtivos()[SportsOddsApiIo.Basquete].Should().NotContain("Player Props");

        _opcoes.Props = true;
        _proc.Processar(Msg().Replace("\"seq\":1", "\"seq\":2"));
        var prop = _book.Listar().Single().Mercados.Single(m => m.Mercado.Tipo.StartsWith("prop_"));
        prop.Mercado.Tipo.Should().Be("prop_lebron-james-points_25.5");
        prop.Mercado.Nome.Should().Be("LeBron James (Points)");
        _opcoes.MercadosAtivos()[SportsOddsApiIo.Basquete].Should().EndWith(",Player Props");
    }

    /// <summary>POST /v3/settlements/grade falso: responde por ref; guarda corpos e queries.</summary>
    private sealed class GradeFalso : HttpMessageHandler, IHttpClientFactory
    {
        public List<JsonElement> Corpos { get; } = new();
        public List<string> Queries { get; } = new();
        public Func<string, (string Result, string? Reason, bool Final)> Responder { get; set; } = _ => ("pending", "awaiting_result", false);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri!.AbsolutePath.Should().Be("/v3/settlements/grade");
            Queries.Add(request.RequestUri.Query);
            var corpo = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone();
            Corpos.Add(corpo);
            var grades = corpo.GetProperty("selections").EnumerateArray().Select(s =>
            {
                var r = s.GetProperty("ref").GetString()!;
                var (result, reason, final) = Responder(r);
                return new { @ref = r, eventId = s.GetProperty("eventId").GetInt64(), result, reason, final };
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { grades })) };
        }
    }
}
