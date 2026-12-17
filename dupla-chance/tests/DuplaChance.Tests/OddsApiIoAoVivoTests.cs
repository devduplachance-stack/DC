using System.Net;
using System.Text.Json;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.OddsApiIo;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Fase 2: WebSocket do odds-api.io. Mensagens no formato REAL da doc (api-reference/websocket): welcome,
// created/updated/deleted/no_markets (com seq e bookie), score/status/clock (sem seq), resync_required,
// replay_complete. Nenhum teste abre socket nem chama a rede.
public sealed class OddsApiIoAoVivoTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 15, 20, 30, 0, TimeSpan.Zero);
    private static readonly long Ts = Agora.ToUnixTimeSeconds();
    private const string Chave = "chave-ws-de-teste";
    private const long Id = 63017989;
    private static readonly FixtureId Jogo = new("oi-63017989");
    private static readonly LigaResolvida Epl = new("england-premier-league", "soccer_epl", "Premier League", "Inglaterra", "premier-league");

    private sealed class Cena
    {
        public readonly RelogioFixo Relogio = new(Agora);
        public readonly PriceBook Book;
        public readonly FonteResultados Resultados = new();
        public readonly List<JogoEncerrado> Fins = new();
        public readonly OddsApiIoOpcoes Opcoes = new() { ApiKey = Chave };
        public readonly ProcessadorAoVivo Proc;

        public Cena(bool semear = true)
        {
            Book = new PriceBook(Relogio);
            Resultados.JogoEncerrado += Fins.Add;
            Proc = new ProcessadorAoVivo(Book, Resultados, new Precificador(Options.Create(new PrecificacaoOpcoes())), Opcoes, Relogio,
                NullLogger.Instance);
            if (semear)
                Proc.Semear(Evento("live", """{"home":0,"away":0,"periods":{}}"""), Epl);
        }

        public ResultadoMensagemWs P(string json) => Proc.Processar(json);
        public Price? Preco(string selecao) => Book.ObterPreco(new SelectionId($"oi-63017989:{selecao}"));
        public bool Aberto(string mercado) => Book.MercadoAberto(new MarketId($"oi-63017989:{mercado}"));
        public JogoNoBook? NoBook => Book.Listar().FirstOrDefault(j => j.Jogo.Id == Jogo);
    }

    private static OiEvento Evento(string status, string? scores = null, string? clock = null) =>
        JsonSerializer.Deserialize<OiEvento>($$"""
        {"id": {{Id}}, "home": "Arsenal", "away": "Chelsea", "date": "2026-12-15T19:45:00Z", "status": "{{status}}",
         "sport": {"name":"Football","slug":"football"}, "league": {"name":"England - Premier League","slug":"england-premier-league"}
         {{(scores is null ? "" : $", \"scores\": {scores}")}} {{(clock is null ? "" : $", \"clock\": {clock}")}} }
        """, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static string Iso(DateTimeOffset t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    // updated/created no formato da doc ("id" string, "bookie", "markets" como /odds).
    private static string Odds(string tipo, string bookie, long? seq, string casa, string empate, string fora, long? ts = null,
        string? extra = null, DateTimeOffset? atualizado = null) => $$"""
        {"type": "{{tipo}}", {{(seq is { } s ? $"\"seq\": {s}," : "")}} "timestamp": {{ts ?? Ts}}, "id": "{{Id}}", "bookie": "{{bookie}}",
         "url": "https://example.test/{{Id}}",
         "markets": [
           {"name": "ML", "updatedAt": "{{Iso(atualizado ?? Agora)}}", "odds": [{"home": "{{casa}}", "draw": "{{empate}}", "away": "{{fora}}", "max": 500}]},
           {"name": "Totals", "updatedAt": "{{Iso(atualizado ?? Agora)}}", "odds": [{"hdp": 2.5, "over": "1.85", "under": "2.10", "max": 500}]}
           {{extra ?? ""}}
         ]}
        """;

    private const string Welcome = """
        {"type":"welcome","message":"Connected to OddsAPI WebSocket","user_id":"user123","bookmakers":["Bet365","Betfair Exchange"],
         "sport_filter":["Football"],"leagues_filter":["england-premier-league"],"event_id_filter":[],"status_filter":"live",
         "market_filter":["ML","TOTALS"],"channels":["odds","scores","status"],"connected_at":"2026-12-15T20:30:00Z"}
        """;

    // ---------- tipos de mensagem ----------

    [Fact]
    public void Welcome_e_tipo_desconhecido_sao_aceitos_sem_efeito()
    {
        var c = new Cena();
        c.P(Welcome).Acao.Should().Be(AcaoWs.Nenhuma);
        c.P("""{"type":"algo_novo","id":"1"}""").Acao.Should().Be(AcaoWs.Nenhuma);
        c.P("nao e json").Tipo.Should().Be("invalida");
        c.Proc.LastSeq.Should().BeNull();
    }

    [Fact]
    public void Created_e_updated_viram_mercados_AO_VIVO_no_book_pela_mesma_esteira_do_REST()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 482917, "1.85", "3.25", "4.20")).Acao.Should().Be(AcaoWs.Nenhuma);

        var j = c.NoBook!;
        j.Jogo.Status.Should().Be(FixtureStatus.Live);
        j.Mercados.Select(m => m.Mercado.Tipo).Should().BeEquivalentTo("1x2", "dupla_chance", "empate_anula", "total_gols_2.5"); // DC e empate anula derivados do 1x2
        j.Mercados.Should().OnlyContain(m => m.Mercado.AoVivo && m.Aberto);
        var antes = c.Preco("1x2:casa")!;
        // Varejo (1 casa): 1x2 com 6% + 2 pontos.
        antes.Odd.Should().Be(Precificador.OddComMargem(ReferenciaSemVig.DeVig([1.85m, 3.25m, 4.20m])[0], 0.10m));

        c.P(Odds("updated", "Bet365", 482950, "1.70", "3.50", "4.80"));
        var depois = c.Preco("1x2:casa")!;
        depois.Odd.Should().BeLessThan(antes.Odd);
        depois.Version.Should().BeGreaterThan(antes.Version);
        c.Proc.LastSeq.Should().Be(482950);
    }

    [Fact]
    public void Updated_igual_nao_muda_a_versao_do_preco()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20"));
        var v = c.Preco("1x2:casa")!.Version;
        c.P(Odds("updated", "Bet365", 2, "1.85", "3.25", "4.20"));
        c.Preco("1x2:casa")!.Version.Should().Be(v);
    }

    [Fact]
    public void Deleted_e_no_markets_limpam_o_board_da_casa_e_o_mercado_suspende_ou_cai_para_outra()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 10, "1.85", "3.25", "4.20"));
        c.P(Odds("created", "Betfair Exchange", 11, "1.90", "3.30", "4.30",
            extra: "")); // sem lay: nao ancora como exchange; com 2 casas = mediana
        c.Aberto("1x2").Should().BeTrue();

        c.P($$$"""{"type":"no_markets","seq":12,"timestamp":{{{Ts}}},"id":"{{{Id}}}","bookie":"Betfair Exchange","markets":[]}""");
        c.Aberto("1x2").Should().BeTrue("a Bet365 ainda precifica");

        c.P($$$"""{"type":"deleted","seq":13,"timestamp":{{{Ts}}},"id":"{{{Id}}}","bookie":"Bet365","markets":[]}""");
        c.Aberto("1x2").Should().BeFalse("nenhuma casa: o mercado fica suspenso, nunca com preco velho aberto");
        c.Proc.LastSeq.Should().Be(13);
    }

    [Fact]
    public void Score_suspende_tudo_e_o_proximo_preco_depois_do_gol_reabre()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20"));
        c.P($$$$"""{"type":"score","id":"{{{{Id}}}}","timestamp":{{{{Ts + 5}}}},"date":"2026-12-15T19:45:00Z","scores":{"home":1,"away":0,"periods":{"p1":{"home":1,"away":0}}},"clock":{"minute":38,"playedSeconds":2250,"period":1,"running":true,"statusDetail":"1st half"}}""");

        c.Aberto("1x2").Should().BeFalse();
        c.Aberto("total_gols_2.5").Should().BeFalse();
        c.Proc.Obter(Jogo)!.Suspenso.Should().BeTrue();
        c.Proc.Obter(Jogo)!.PlacarCasa.Should().Be(1);

        // Preco de ANTES do gol (timestamp menor) nao reabre.
        c.P(Odds("updated", "Bet365", 2, "1.50", "4.00", "6.00", ts: Ts + 2));
        c.Aberto("1x2").Should().BeFalse();

        c.P(Odds("updated", "Bet365", 3, "1.40", "4.50", "7.50", ts: Ts + 20));
        c.Aberto("1x2").Should().BeTrue();
        c.Proc.Obter(Jogo)!.Suspenso.Should().BeFalse();
    }

    [Fact]
    public void Score_sem_mudanca_de_placar_nao_suspende()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20"));
        c.P($$$$"""{"type":"score","id":"{{{{Id}}}}","timestamp":{{{{Ts}}}},"scores":{"home":0,"away":0,"periods":{}}}""");
        c.Aberto("1x2").Should().BeTrue();
    }

    [Fact]
    public void Clock_conta_para_frente_enquanto_running_e_para_quando_nao()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20"));
        c.P($$$"""{"type":"clock","id":"{{{Id}}}","timestamp":{{{Ts}}},"clock":{"minute":67,"playedSeconds":4023,"period":2,"running":true,"statusDetail":"2nd half"}}""");
        c.Proc.Obter(Jogo)!.SegundosJogados.Should().Be(4023);

        c.Relogio.Agora = Agora.AddSeconds(25);
        c.Proc.Obter(Jogo)!.SegundosJogados.Should().Be(4048);
        c.Proc.Obter(Jogo)!.Minuto.Should().Be(68);

        c.P($$$"""{"type":"clock","id":"{{{Id}}}","timestamp":{{{Ts + 25}}},"clock":{"minute":68,"playedSeconds":4050,"period":2,"running":false,"statusDetail":"VAR"}}""");
        c.Relogio.Agora = Agora.AddSeconds(90);
        c.Proc.Obter(Jogo)!.SegundosJogados.Should().Be(4050);
        c.Proc.Obter(Jogo)!.RelogioRodando.Should().BeFalse();
    }

    [Fact]
    public void Odd_velha_no_ao_vivo_suspende_o_mercado()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20", atualizado: Agora.AddMinutes(-10)));
        c.NoBook!.Mercados.Should().BeEmpty("odd de 10 min no ao vivo (limite 180 s) nunca vira preco");
    }

    [Fact]
    public void Spread_rest_of_match_vira_a_linha_do_jogo_inteiro_pelo_placar()
    {
        var c = new Cena();
        c.Proc.Semear(Evento("live", """{"home":1,"away":0,"periods":{}}"""), Epl);
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20", extra: """
            ,{"name":"Spread","updatedAt":"2026-12-15T20:30:00Z","odds":[{"hdp":0,"home":"1.90","away":"1.95","basis":"rest_of_match"}]}
            """));
        // rest_of_match 0 a 1-0 = full_match -1 (doc).
        c.NoBook!.Mercados.Select(m => m.Mercado.Tipo).Should().Contain("handicap_-1.0").And.NotContain("handicap_0.0");
    }

    // ---------- seq / lastSeq ----------

    [Fact]
    public void Update_sem_seq_e_aplicado_mas_nao_mexe_no_lastSeq_e_seq_menor_nao_volta()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 500, "1.85", "3.25", "4.20"));
        c.P(Odds("updated", "Bet365", null, "1.60", "3.80", "5.50"));
        c.Proc.LastSeq.Should().Be(500);
        c.Preco("1x2:casa")!.Odd.Should().BeLessThan(1.85m, "aplicado mesmo sem seq");

        c.P(Odds("updated", "Bet365", 450, "1.60", "3.80", "5.50")); // replay pos-restart com seq <= lastSeq
        c.Proc.LastSeq.Should().Be(500);
    }

    [Fact]
    public void Score_status_e_clock_nao_tem_seq_e_nao_mexem_no_lastSeq()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 77, "1.85", "3.25", "4.20"));
        c.P($$$"""{"type":"score","id":"{{{Id}}}","timestamp":{{{Ts}}},"scores":{"home":1,"away":0}}""");
        c.P($$$"""{"type":"clock","id":"{{{Id}}}","timestamp":{{{Ts}}},"clock":{"playedSeconds":100,"running":true}}""");
        c.Proc.LastSeq.Should().Be(77);
    }

    [Fact]
    public void Resync_required_descarta_o_lastSeq_e_pede_snapshot()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 900, "1.85", "3.25", "4.20"));
        c.P("""{"type":"resync_required","reason":"replay_limit_exceeded"}""").Acao.Should().Be(AcaoWs.Resync);
        c.Proc.LastSeq.Should().BeNull();
    }

    [Theory]
    [InlineData("replayed", true, AcaoWs.Nenhuma)]
    [InlineData("snapshot", true, AcaoWs.Nenhuma)]
    [InlineData("resync_required", false, AcaoWs.Resync)]
    [InlineData("live", true, AcaoWs.Resync)]   // com lastSeq e "live" = nada do que perdeu foi reenviado
    [InlineData("live", false, AcaoWs.Nenhuma)] // conexao nova sem lastSeq: normal
    public void Replay_complete_por_outcome(string outcome, bool comLastSeq, AcaoWs esperada)
    {
        var c = new Cena();
        c.Proc.IniciarConexao(comLastSeq);
        c.P($$$"""{"type":"replay_complete","outcome":"{{{outcome}}}","last_seq":100,"through_seq":120}""").Acao.Should().Be(esperada);
    }

    [Fact]
    public void Odds_de_evento_sem_metadados_pedem_busca_em_events()
    {
        var c = new Cena(semear: false);
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20")).EventosDesconhecidos.Should().Equal(Id);
        c.Proc.Semear(Evento("live"), Epl);
        c.NoBook!.Mercados.Should().NotBeEmpty("o board guardado e aplicado quando os metadados chegam");
    }

    [Fact]
    public void Evento_de_liga_fora_do_catalogo_e_ignorado_dali_em_diante()
    {
        var c = new Cena(semear: false);
        c.Proc.Semear(Evento("live"), liga: null);
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20")).EventosDesconhecidos.Should().BeEmpty();
        c.NoBook.Should().BeNull();
    }

    // ---------- reconexao / close codes ----------

    public static TheoryData<FimConexaoWs, int, double> Atrasos => new()
    {
        { new FimConexaoWs(1000, "closed by server"), 1, 2 },
        { new FimConexaoWs(1012, "server restart, reconnect"), 1, 2 },
        { new FimConexaoWs(1013, "reconnect cooldown, retry in a few seconds"), 1, 5 },
        { new FimConexaoWs(1008, "client too slow, send buffer full"), 3, 2 },
        { new FimConexaoWs(1008, "connection limit reached, newer connection opened"), 1, 30 },
        { new FimConexaoWs(1011, "internal error"), 1, 2 },
        { new FimConexaoWs(1006, "sem frame de close"), 3, 8 },
        { new FimConexaoWs(1006, "sem frame de close"), 10, 60 },
        { new FimConexaoWs(null, "429", HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(42)), 1, 42 },
        { new FimConexaoWs(null, "429", HttpStatusCode.TooManyRequests), 1, 60 },
        { new FimConexaoWs(null, "426", HttpStatusCode.UpgradeRequired), 1, 60 },
        { new FimConexaoWs(null, "401", HttpStatusCode.Unauthorized), 1, 600 },
        { new FimConexaoWs(null, null, Resync: true), 4, 2 },
    };

    [Theory]
    [MemberData(nameof(Atrasos))]
    public void Atraso_de_reconexao_por_close_code_e_recusa(FimConexaoWs fim, int falhas, double segundos)
        => OddsApiIoAoVivo.AtrasoReconexao(fim, falhas, new OddsApiIoOpcoes(), jitter: 0.5).TotalSeconds.Should().Be(segundos);

    [Fact]
    public void Deflate_permessage_e_obrigatorio_no_ClientWebSocket()
    {
        using var ws = ConexaoWsCliente.Criar();
        ws.Options.DangerousDeflateOptions.Should().NotBeNull("sem permessage-deflate o servidor devolve HTTP 426");
        ws.Options.KeepAliveInterval.Should().Be(TimeSpan.FromSeconds(30));
        ws.Options.CollectHttpResponseDetails.Should().BeTrue("para ler status e Retry-After de uma recusa (429)");
    }

    // ---------- SSE do placar/relogio/status ----------

    private const string Gol = """{"type":"score","id":"63017989","timestamp":TS,"scores":{"home":1,"away":0,"periods":{"p1":{"home":1,"away":0}}},"clock":{"minute":38,"playedSeconds":2250,"period":1,"running":true}}""";

    [Fact]
    public void Placar_relogio_e_status_vao_para_o_SSE_como_evento_aovivo()
    {
        var c = new Cena();
        var barramento = new BarramentoPrecos(c.Book, new PriceBookOddsPort(c.Book, new AjusteOddsFixo()), new AjusteOddsFixo());
        c.Proc.EstadoMudou += barramento.PublicarAoVivo;
        using var sse = barramento.Assinar();
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20"));

        c.P(Gol.Replace("TS", (Ts + 5).ToString()));
        c.P($$$"""{"type":"clock","id":"{{{Id}}}","clock":{"minute":45,"playedSeconds":2700,"period":1,"running":false,"statusDetail":"HT"}}""");
        c.P("""{"type":"status","id":"63017989","status":"settled","scores":{"home":2,"away":0,"periods":{"ft":{"home":2,"away":0}}}}""");

        var aoVivo = new List<EventoAoVivoResposta>();
        while (sse.Leitor.TryRead(out var e))
            if (e.Tipo == BarramentoPrecos.TipoAoVivo)
                aoVivo.Add((EventoAoVivoResposta)e.Dados);

        aoVivo.Should().Contain(e => e.Jogo == Jogo.Value && e.PlacarCasa == 1 && e.PlacarFora == 0 && e.Minuto == 38 && e.Suspenso && e.Status == "live",
            "o gol sai no SSE com o mercado suspenso");
        aoVivo.Should().Contain(e => e.SegundosJogados == 2700 && e.RelogioRodando == false, "o relogio parado (intervalo) tambem");
        aoVivo.Last().Should().Match<EventoAoVivoResposta>(e => e.Status == "settled" && e.PlacarCasa == 2,
            "o fim tira o jogo do ao vivo no front");
    }

    [Fact]
    public void Mesmo_estado_nao_repete_evento_aovivo()
    {
        var c = new Cena();
        var eventos = new List<EventoAoVivoResposta>();
        c.Proc.EstadoMudou += eventos.Add;
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20"));
        var n = eventos.Count;

        c.P(Odds("updated", "Bet365", 2, "1.70", "3.40", "4.80")); // so odd: o placar/relogio nao mudou

        eventos.Should().HaveCount(n);
    }

    // ---------- transicao pre-jogo -> ao vivo ----------

    [Fact]
    public void Pre_jogo_vira_ao_vivo_e_o_REST_em_cache_nao_desfaz_o_ao_vivo_ate_o_fim()
    {
        // Retrato pre-jogo (o que o REST poria): o mesmo jogo Scheduled e os mesmos ids de mercado, sem AoVivo.
        var molde = new Cena();
        molde.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20"));
        var jm = molde.NoBook!;
        LoteOdds PreJogo(int versao) => new(
            [jm.Jogo with { Status = FixtureStatus.Scheduled, Inicio = Agora.AddMinutes(10) }],
            jm.Mercados.Select(m => m.Mercado with { AoVivo = false, Estado = PriceState.Open }).ToList(),
            jm.Mercados.SelectMany(m => m.Selecoes).Select(x => x.Selecao).ToList(),
            jm.Mercados.SelectMany(m => m.Selecoes).Select(x => x.Preco! with { Odd = 9.99m, Version = versao }).ToList());

        var c = new Cena(semear: false);
        c.Book.Reconciliar(PreJogo(1), Agora);
        c.NoBook!.Jogo.Status.Should().Be(FixtureStatus.Scheduled);
        c.NoBook.Mercados.Should().OnlyContain(m => !m.Mercado.AoVivo && m.Aberto, "antes do inicio: board do REST");

        // Comecou: o /events live semeia e o WS traz as odds ao vivo.
        c.Relogio.Agora = Agora.AddMinutes(11);
        c.Proc.Semear(Evento("live", """{"home":0,"away":0,"periods":{}}"""), Epl);
        var inicio = Agora.AddMinutes(11);
        c.P(Odds("created", "Bet365", 2, "1.85", "3.25", "4.20", ts: inicio.ToUnixTimeSeconds(), atualizado: inicio));
        c.NoBook!.Jogo.Status.Should().Be(FixtureStatus.Live);
        c.Aberto("1x2").Should().BeTrue();
        c.NoBook.Mercados.Single(m => m.Mercado.Tipo == "1x2").Mercado.AoVivo.Should().BeTrue();
        var oddAoVivo = c.Preco("1x2:casa")!.Odd;

        // O ciclo REST ainda manda o retrato pre-jogo em cache: nao rebaixa o jogo nem troca o board ao vivo.
        c.Book.Reconciliar(PreJogo(99), c.Relogio.Agora);
        c.NoBook!.Jogo.Status.Should().Be(FixtureStatus.Live);
        c.NoBook.Mercados.Single(m => m.Mercado.Tipo == "1x2").Mercado.AoVivo.Should().BeTrue();
        c.Preco("1x2:casa")!.Odd.Should().Be(oddAoVivo);
        c.Aberto("1x2").Should().BeTrue();

        // Fim: liquida pelo placar e sai do book.
        c.P("""{"type":"status","id":"63017989","status":"settled","scores":{"home":2,"away":1,"periods":{"ft":{"home":2,"away":1}}}}""");
        c.Fins.Should().ContainSingle(f => f.JogoId == Jogo && f.PlacarCasa == 2 && f.PlacarFora == 1);
        c.Aberto("1x2").Should().BeFalse();
    }

    [Fact]
    public void Mercado_suspenso_ao_vivo_continua_no_book_fechado()
    {
        var c = new Cena();
        c.P(Odds("created", "Bet365", 1, "1.85", "3.25", "4.20"));
        c.P($$$"""{"type":"no_markets","seq":2,"timestamp":{{{Ts}}},"id":"{{{Id}}}","bookie":"Bet365","markets":[]}""");

        var mk = c.NoBook!.Mercados.Single(m => m.Mercado.Tipo == "1x2");
        mk.Aberto.Should().BeFalse("suspenso: nao aceita aposta");
        mk.Mercado.Estado.Should().Be(PriceState.Suspended, "mas nao some da tela");
    }

    // ---------- reconexao: no maximo 1 por minuto ----------

    [Theory]
    [InlineData(2, 10, 50)]   // 1000/1012 (2 s) depois de 10 s conectado: espera ate fechar o minuto
    [InlineData(2, 300, 2)]   // conexao longa: o minuto ja passou, vale o backoff
    [InlineData(120, 5, 120)] // backoff/Retry-After maior: fica
    public void Reconexao_respeita_no_maximo_uma_conexao_nova_por_minuto(double atraso, double conectadoPor, double esperado)
        => OddsApiIoAoVivo.ComIntervaloMinimo(TimeSpan.FromSeconds(atraso), Agora, Agora.AddSeconds(conectadoPor), new OddsApiIoOpcoes())
            .TotalSeconds.Should().Be(esperado);

    [Fact]
    public void Intervalo_minimo_configurado_abaixo_de_60_vale_60()
        => OddsApiIoAoVivo.ComIntervaloMinimo(TimeSpan.FromSeconds(2), Agora, Agora, new OddsApiIoOpcoes { IntervaloMinimoConexaoSegundos = 5 })
            .TotalSeconds.Should().Be(60);

    // ---------- laco da conexao (fakes de REST e de WebSocket) ----------

    [Fact]
    public async Task Conexao_usa_os_filtros_reais_rebusca_placar_em_events_e_reconecta_com_lastSeq()
    {
        var c = new Cena(semear: false);
        var rest = new RestFalso();
        var ws = new WsFalso(Welcome, Odds("created", "Bet365", 1000, "1.85", "3.25", "4.20"));
        var servico = Servico(c, rest, () => ws);

        var fim = await servico.ConectarUmaVezAsync(CancellationToken.None);

        var q = ws.Uri!.Query;
        Param(q, "apiKey").Should().Be(Chave);
        Param(q, "channels").Should().Be("odds,scores,status");
        Param(q, "markets").Should().Be("ML,Double Chance,Both Teams To Score,Totals,Spread,European Handicap", "so os principais do ao vivo: a cauda pre-jogo fica de fora");
        Param(q, "sport").Should().Be("football,basketball,american-football", "por esporte: todas as ligas ao vivo");
        Param(q, "leagues").Should().BeNull("sem filtro de ligas (e sem o teto de 20)");
        Param(q, "status").Should().Be("live");
        Param(q, "includeOrderBook").Should().Be("true");
        Param(q, "replayComplete").Should().Be("true");
        Param(q, "lastSeq").Should().BeNull("primeira conexao");
        ws.Uri.Host.Should().Be("api.odds-api.io");
        ws.Uri.AbsolutePath.Should().Be("/v3/ws");

        // Placar/status nao sao replayados: GET /events live ao conectar.
        rest.Pedidos.Should().Contain(p => p.Rota == "/v3/events" && Param(p.Query, "status") == "live");
        c.Proc.Obter(Jogo)!.PlacarCasa.Should().Be(1, "o placar veio do /events");
        fim.Codigo.Should().Be(1000);
        c.Proc.LastSeq.Should().Be(1000);

        var ws2 = new WsFalso();
        await Servico(c, rest, () => ws2).ConectarUmaVezAsync(CancellationToken.None);
        Param(ws2.Uri!.Query, "lastSeq").Should().Be("1000");
    }

    [Fact]
    public async Task Resync_required_faz_snapshot_REST_com_includeSeq_e_usa_o_seq_dele()
    {
        var c = new Cena(semear: false);
        var rest = new RestFalso { SeqSnapshot = 777000 };
        var ws = new WsFalso(Welcome, Odds("created", "Bet365", 1000, "1.85", "3.25", "4.20"),
            """{"type":"resync_required","reason":"snapshot_truncated"}""", Odds("updated", "Bet365", 1001, "1.20", "6.0", "12.0"));
        var fim = await Servico(c, rest, () => ws).ConectarUmaVezAsync(CancellationToken.None);

        fim.Resync.Should().BeTrue();
        ws.Fechou.Should().BeTrue("fecha para reconectar com o seq do snapshot");
        var snap = rest.Pedidos.Single(p => p.Rota == "/v3/odds/multi");
        Param(snap.Query, "includeSeq").Should().Be("true");
        Param(snap.Query, "eventIds").Should().Be(Id.ToString());
        c.Proc.LastSeq.Should().Be(777000);
        c.Preco("1x2:casa")!.Odd.Should().NotBe(Precificador.OddComMargem(ReferenciaSemVig.DeVig([1.20m, 6.0m, 12.0m])[0], 0.10m),
            "a mensagem depois do resync nao foi processada (a conexao foi trocada)");
    }

    [Fact]
    public async Task Handshake_429_devolve_o_Retry_After_e_nao_vaza_a_chave()
    {
        var c = new Cena(semear: false);
        var ws = new WsFalso { Recusa = new ConexaoWsRecusadaException(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(42), "odds-api.io WS: handshake recusado (HTTP 429).") };
        var fim = await Servico(c, new RestFalso(), () => ws).ConectarUmaVezAsync(CancellationToken.None);

        fim.Recusa.Should().Be(HttpStatusCode.TooManyRequests);
        fim.RetryAfter.Should().Be(TimeSpan.FromSeconds(42));
        fim.Motivo.Should().NotContain(Chave);
        OddsApiIoAoVivo.AtrasoReconexao(fim, 1, c.Opcoes).Should().Be(TimeSpan.FromSeconds(42));
    }

    [Fact]
    public async Task Sem_esporte_ativo_nao_conecta()
    {
        var c = new Cena(semear: false);
        c.Opcoes.Mercados["tennis"] = "ML"; // so tenis, com Feed:Tenis desligado
        var ws = new WsFalso();
        var fim = await Servico(c, new RestFalso(), () => ws).ConectarUmaVezAsync(CancellationToken.None);
        fim.SemEsportes.Should().BeTrue();
        ws.Uri.Should().BeNull();
    }

    [Fact]
    public async Task Liga_fora_do_catalogo_chega_pelo_filtro_de_esporte_e_e_ignorada_sem_custo()
    {
        var c = new Cena(semear: false);
        var rest = new RestFalso();
        // 999: jogo ao vivo da J-League (fora do catalogo): a varredura o marca como ignorado.
        var odds999 = Odds("created", "Bet365", 5, "2.10", "3.10", "3.40").Replace($"\"id\": \"{Id}\"", "\"id\": \"999\"");
        var ws = new WsFalso(Welcome, odds999, Odds("created", "Bet365", 6, "1.85", "3.25", "4.20"),
            """{"type":"status","id":"999","timestamp":1,"status":"settled","scores":{"home":1,"away":0}}""");

        await Servico(c, rest, () => ws).ConectarUmaVezAsync(CancellationToken.None);

        c.Book.Listar().Select(j => j.Jogo.Id.Value).Should().Equal("oi-63017989");
        rest.Pedidos.Should().NotContain(p => p.Rota == "/v3/events/999", "ja sabido como ignorado pela varredura");
        c.Proc.LastSeq.Should().Be(6);
    }

    [Fact]
    public void Mais_de_20_ligas_nao_limitam_o_ao_vivo()
    {
        var c = new Cena(semear: false);
        var q = Servico(c, new RestFalso(), () => new WsFalso()).Query(null)!;
        q.Should().NotContain("leagues=");
        Param(q, "sport")!.Split(',').Should().HaveCountLessThanOrEqualTo(10);
    }

    // ---------- registro ----------

    [Fact]
    public void WebSocket_true_registra_o_ao_vivo_real_e_nunca_o_simulador()
    {
        var sp = Registrar(new()
        {
            ["Feed:Fonte"] = "oddsapiio", ["Feed:OddsApiIo:WebSocket"] = "true", ["Feed:SimularAoVivo"] = "true",
        });
        var hosted = Hosted(sp);
        hosted.Should().Contain(nameof(OddsApiIoAoVivo)).And.NotContain(h => h.Contains("Simulad"));
        sp.Any(d => d.ServiceType == typeof(IEstadoAoVivo)).Should().BeTrue();
    }

    [Fact]
    public void WebSocket_false_e_padrao_nada_ao_vivo()
    {
        var sp = Registrar(new() { ["Feed:Fonte"] = "oddsapiio" });
        Hosted(sp).Should().NotContain(nameof(OddsApiIoAoVivo));
        sp.Any(d => d.ServiceType == typeof(IEstadoAoVivo)).Should().BeFalse();
    }

    // ---------- apoio ----------

    private static IServiceCollection Registrar(Dictionary<string, string?> valores)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(valores).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        new IngestaoModule().RegistrarServicos(services, config);
        return services;
    }

    private static List<string> Hosted(IServiceCollection sp)
        => sp.Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType?.Name ?? d.ImplementationFactory?.Method.ReturnType.Name ?? "?").ToList();

    [Fact]
    public async Task Laco_reconecta_no_maximo_uma_vez_por_minuto_e_rebusca_o_placar_a_cada_conexao()
    {
        var c = new Cena(semear: false);
        var rest = new RestFalso();
        var esperas = new List<TimeSpan>();
        using var fim = new CancellationTokenSource();
        var opcoes = Options.Create(c.Opcoes);
        var servico = new OddsApiIoAoVivo(new OddsApiIoClient(rest, opcoes, c.Relogio, (_, _) => Task.CompletedTask), c.Proc,
            () => new WsFalso(Welcome), opcoes, c.Relogio, NullLogger<OddsApiIoAoVivo>.Instance,
            esperar: (t, _) =>
            {
                esperas.Add(t);
                c.Relogio.Agora += t;
                if (esperas.Count == 3) fim.Cancel();
                return Task.CompletedTask;
            });

        await servico.StartAsync(fim.Token);
        await servico.ExecuteTask!;

        // Servidor fecha com 1000 logo depois do welcome (2 s de backoff): mesmo assim, 1 conexao nova por minuto.
        esperas.Should().HaveCount(3).And.OnlyContain(t => t >= TimeSpan.FromSeconds(60));
        // Placar/relogio/status nao sao replayados: cada conexao rebusca /events live.
        rest.Pedidos.Count(p => p.Rota == "/v3/events" && Param(p.Query, "status") == "live").Should().BeGreaterOrEqualTo(3 * 3);
    }

    private static OddsApiIoAoVivo Servico(Cena c, RestFalso rest, Func<IConexaoWs> ws)
    {
        var opcoes = Options.Create(c.Opcoes);
        var cliente = new OddsApiIoClient(rest, opcoes, c.Relogio, (_, _) => Task.CompletedTask);
        return new OddsApiIoAoVivo(cliente, c.Proc, ws, opcoes, c.Relogio, NullLogger<OddsApiIoAoVivo>.Instance,
            esperar: (_, _) => Task.CompletedTask);
    }

    internal static string? Param(string query, string nome)
        => query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
            .Where(p => p[0] == nome).Select(p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : "")).FirstOrDefault();

    /// <summary>WebSocket falso: devolve as mensagens em ordem e depois um close 1000.</summary>
    private sealed class WsFalso(params string[] mensagens) : IConexaoWs
    {
        private readonly Queue<string> _fila = new(mensagens);
        public Uri? Uri { get; private set; }
        public bool Fechou { get; private set; }
        public ConexaoWsRecusadaException? Recusa { get; init; }

        public Task ConectarAsync(Uri uri, CancellationToken ct)
        {
            if (Recusa is not null) throw Recusa;
            Uri = uri;
            return Task.CompletedTask;
        }

        public Task<RecebidoWs> ReceberAsync(CancellationToken ct)
            => Task.FromResult(_fila.TryDequeue(out var m) ? new RecebidoWs(m) : new RecebidoWs(null, 1000, "closed by server"));

        public Task FecharAsync(CancellationToken ct) { Fechou = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>REST falso do odds-api.io para o ao vivo: /bookmakers, /leagues, /events (live: placar 1-0), /odds/multi (X-OddsAPI-Seq).</summary>
    private sealed class RestFalso : HttpMessageHandler, IHttpClientFactory
    {
        public sealed record Pedido(string Rota, string Query);
        public List<Pedido> Pedidos { get; } = new();
        public long? SeqSnapshot { get; init; }
        public int EventosEpl { get; init; } = 3;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            uri.Host.Should().Be("api.odds-api.io");
            Pedidos.Add(new Pedido(uri.AbsolutePath, uri.Query));
            var corpo = uri.AbsolutePath switch
            {
                "/v3/bookmakers" => """[{"name":"Bet365","active":true,"status":"ok"}]""",
                "/v3/leagues" => Param(uri.Query, "sport") == "football"
                    ? $$"""[{"name":"England - Premier League","slug":"england-premier-league","eventsCount":{{EventosEpl}}}]""" : "[]",
                "/v3/events" when Param(uri.Query, "sport") == "football" && Param(uri.Query, "status") == "live" => $$$$"""
                    [{"id":{{{{Id}}}},"home":"Arsenal","away":"Chelsea","date":"2026-12-15T19:45:00Z","status":"live",
                      "sport":{"slug":"football"},"league":{"slug":"england-premier-league"},
                      "scores":{"home":1,"away":0,"periods":{"p1":{"home":1,"away":0}}},
                      "clock":{"minute":50,"playedSeconds":2990,"period":2,"running":true}},
                     {"id":999,"home":"Kashima","away":"Urawa","date":"2026-12-15T19:45:00Z","status":"live",
                      "sport":{"slug":"football"},"league":{"slug":"japan-j1-league"},"scores":{"home":0,"away":0}}]
                    """,
                "/v3/odds/multi" => $$$$"""
                    [{"id":{{{{Id}}}},"home":"Arsenal","away":"Chelsea","date":"2026-12-15T19:45:00Z","status":"live",
                      "bookmakers":{"Bet365":[{"name":"ML","updatedAt":"2026-12-15T20:30:00Z","odds":[{"home":"1.30","draw":"5.00","away":"9.00"}]}]}}]
                    """,
                _ => "[]",
            };
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(corpo) };
            if (uri.AbsolutePath == "/v3/odds/multi" && SeqSnapshot is { } s) r.Headers.Add("X-OddsAPI-Seq", s.ToString());
            return Task.FromResult(r);
        }
    }
}
