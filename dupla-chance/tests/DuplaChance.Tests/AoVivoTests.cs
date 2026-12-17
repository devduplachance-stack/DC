using DuplaChance.Carteira;
using DuplaChance.Ingestao;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Ao vivo: regra de aberto do book, aceite com atraso e o simulador (motor) que dirige os jogos.
public sealed class AoVivoTests : IAsyncLifetime, IDisposable
{
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly RelogioFixo _relogio = new(DateTimeOffset.UtcNow);
    private readonly PriceBook _book;
    private readonly AtualizadorPrecos _atualizador;
    private readonly WalletService _carteira;
    private readonly EsperaGravada _espera = new();
    private readonly BetAcceptanceService _aceitacao;
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public AoVivoTests()
    {
        _book = new PriceBook(_relogio);
        _atualizador = new AtualizadorPrecos(new FeedSimulado(_relogio), _book, _relogio);
        _carteira = new WalletService(_bancoCarteira.Db);
        _aceitacao = new BetAcceptanceService(
            _bancoBilhetes.Db,
            new ContaConsulta(_bancoCarteira.Db),
            new PriceBookOddsPort(_book, new AjusteOddsFixo()),
            new RiskEvaluator(Options.Create(new ParametrosRisco())),
            _carteira,
            _relogio,
            Options.Create(new AceiteOpcoes { AtrasoAceiteAoVivoSegundos = 2 }),
            _espera);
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

    // ---------- apoio ----------

    private sealed class EsperaGravada : IEsperaAceiteAoVivo
    {
        public List<TimeSpan> Esperas { get; } = [];
        public Action? Durante { get; set; }

        public void Esperar(TimeSpan tempo)
        {
            Esperas.Add(tempo);
            Durante?.Invoke();
        }
    }

    private JogoNoBook Jogo(string id) => _book.Listar().Single(j => j.Jogo.Id.Value == id);
    private MercadoNoBook Mercado(string id) => _book.Listar().SelectMany(j => j.Mercados).Single(m => m.Mercado.Id.Value == id);
    private decimal Odd(string selecao) => _book.ObterPreco(new SelectionId(selecao))!.Odd;
    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;

    /// <summary>Poe o jogo Live com inicio no passado; os mercados listados viram ao vivo.</summary>
    private void PorAoVivo(string jogo, params string[] mercadosAoVivo)
    {
        var j = Jogo(jogo).Jogo;
        _book.Atualizar(new LoteOdds(
            [j with { Status = FixtureStatus.Live, Inicio = _relogio.Agora.AddMinutes(-20) }],
            mercadosAoVivo.Select(m => Mercado(m).Mercado with { AoVivo = true }).ToList(), [], []), _relogio.Agora);
    }

    private void Suspender(string mercado)
        => _book.Atualizar(new LoteOdds([], [Mercado(mercado).Mercado with { Estado = PriceState.Suspended }], [], []), _relogio.Agora);

    private void MudarOdd(string selecao, decimal odd)
    {
        var p = _book.ObterPreco(new SelectionId(selecao))!;
        _book.Atualizar(new LoteOdds([], [], [], [p with { Odd = odd, Version = p.Version + 1 }]), _relogio.Agora);
    }

    private BetSlipInput Aposta(string requestId, params (string Selecao, decimal Odd)[] s)
        => new(
            _cliente,
            s.Length == 1 ? BetType.Simples : BetType.Multipla,
            s.Select(x => new BetSelectionInput(
                new FixtureId(x.Selecao.Split(':')[0]), new MarketId(string.Join(':', x.Selecao.Split(':')[..2])),
                new SelectionId(x.Selecao), x.Odd, 1)).ToList(),
            new Money(100m),
            requestId);

    // ---------- book: regra de aberto ----------

    [Fact]
    public void Mercado_ao_vivo_de_jogo_Live_fica_aberto_depois_do_inicio()
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");

        _book.MercadoAberto(new MarketId("fla-cor:1x2")).Should().BeTrue();
        _book.ObterPreco(new SelectionId("fla-cor:1x2:casa"))!.Estado.Should().Be(PriceState.Open);
        _book.ObterVinculo(new SelectionId("fla-cor:1x2:casa"))!.AoVivo.Should().BeTrue();
    }

    [Fact]
    public void Mercado_pre_jogo_de_jogo_Live_continua_fechado_depois_do_inicio()
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");

        _book.MercadoAberto(new MarketId("fla-cor:dupla_chance")).Should().BeFalse();
        _book.ObterVinculo(new SelectionId("fla-cor:dupla_chance:1x"))!.AoVivo.Should().BeFalse();
    }

    [Fact]
    public void Mercado_ao_vivo_de_jogo_que_nao_esta_Live_segue_a_regra_de_pre_jogo()
    {
        // Marcado ao vivo, mas o jogo continua "agendado" e o inicio ja passou: fechado.
        var j = Jogo("fla-cor").Jogo;
        _book.Atualizar(new LoteOdds([j with { Inicio = _relogio.Agora.AddMinutes(-5) }],
            [Mercado("fla-cor:1x2").Mercado with { AoVivo = true }], [], []), _relogio.Agora);

        _book.MercadoAberto(new MarketId("fla-cor:1x2")).Should().BeFalse();
        _book.ObterVinculo(new SelectionId("fla-cor:1x2:casa"))!.AoVivo.Should().BeFalse();
    }

    [Theory]
    [InlineData(FixtureStatus.Finished)]
    [InlineData(FixtureStatus.Suspended)]
    public void Mercado_ao_vivo_fecha_quando_o_jogo_sai_do_Live(FixtureStatus status)
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");
        _book.Atualizar(new LoteOdds([Jogo("fla-cor").Jogo with { Status = status }], [], [], []), _relogio.Agora);

        _book.MercadoAberto(new MarketId("fla-cor:1x2")).Should().BeFalse();
    }

    [Fact]
    public void Mercado_ao_vivo_suspenso_fica_fechado()
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");
        Suspender("fla-cor:1x2");

        _book.MercadoAberto(new MarketId("fla-cor:1x2")).Should().BeFalse();
        _book.ObterPreco(new SelectionId("fla-cor:1x2:casa"))!.Estado.Should().Be(PriceState.Suspended);
    }

    [Fact]
    public void Jogo_entrando_ao_vivo_publica_catalogo_mudou_e_os_mercados_que_fecharam()
    {
        var deltas = new List<MudancasBook>();
        _book.Mudou += deltas.Add;

        PorAoVivo("fla-cor", "fla-cor:1x2");

        var d = deltas.Should().ContainSingle().Subject;
        d.CatalogoMudou.Should().BeTrue();
        // O 1x2 ao vivo segue aberto (nao aparece); os pre-jogo do jogo fecharam no inicio.
        d.Mercados.Should().Contain(m => m.Mercado.Value == "fla-cor:dupla_chance" && !m.Aberto);
        d.Mercados.Should().NotContain(m => m.Mercado.Value == "fla-cor:1x2");
    }

    // ---------- aceite ----------

    [Fact]
    public void Aceita_selecao_ao_vivo_depois_do_inicio_esperando_o_atraso()
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");

        var r = _aceitacao.Apostar(Aposta("req-1", ("fla-cor:1x2:casa", 1.85m)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        _espera.Esperas.Should().Equal(TimeSpan.FromSeconds(2));
        Saldo().Should().Be(400m);
    }

    [Fact]
    public void Suspensao_durante_o_atraso_recusa_sem_reservar()
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");
        _espera.Durante = () => Suspender("fla-cor:1x2");

        var r = _aceitacao.Apostar(Aposta("req-1", ("fla-cor:1x2:casa", 1.85m)));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be("mercado fechado");
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Odd_mudada_durante_o_atraso_recusa()
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");
        _espera.Durante = () => MudarOdd("fla-cor:1x2:casa", 1.70m);

        var r = _aceitacao.Apostar(Aposta("req-1", ("fla-cor:1x2:casa", 1.85m)));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be("odd mudou");
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Mercado_ao_vivo_ja_suspenso_recusa_sem_esperar()
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");
        Suspender("fla-cor:1x2");

        var r = _aceitacao.Apostar(Aposta("req-1", ("fla-cor:1x2:casa", 1.85m)));

        r.Motivo.Should().Be("mercado fechado");
        _espera.Esperas.Should().BeEmpty();
    }

    // ---------- cashout ao vivo ----------

    private CashoutService Cashout() => new(
        _bancoBilhetes.Db, new PriceBookOddsPort(_book, new AjusteOddsFixo()), _carteira, _relogio, new TravaLiquidacao(),
        Options.Create(new CashoutOpcoes { Margem = 0.06m }), espera: _espera,
        aceite: Options.Create(new AceiteOpcoes { AtrasoAceiteAoVivoSegundos = 2 }));

    private Guid ApostaAoVivoAceita()
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");
        var r = _aceitacao.Apostar(Aposta("req-co", ("fla-cor:1x2:casa", 1.85m)));
        r.Status.Should().Be(PlacementStatus.Aceita);
        _espera.Esperas.Clear();
        return r.BetId!.Value.Value;
    }

    [Fact]
    public void Cashout_ao_vivo_cota_pela_odd_ao_vivo_e_espera_o_atraso_antes_de_pagar()
    {
        var bilhete = ApostaAoVivoAceita();
        var cashout = Cashout();
        var antes = cashout.Cotar(bilhete, _cliente.Value)!;
        antes.Disponivel.Should().BeTrue();

        // A odd ao vivo encurtou (gol do mandante): a cotacao acompanha.
        MudarOdd("fla-cor:1x2:casa", 1.30m);
        var agora = cashout.Cotar(bilhete, _cliente.Value)!;
        agora.Valor.Should().BeGreaterThan(antes.Valor!.Value);

        var r = cashout.Executar(bilhete, _cliente.Value, agora.Valor!.Value, agora.Versao);

        r!.Executado.Should().BeTrue();
        _espera.Esperas.Should().Equal(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void Cashout_ao_vivo_com_odd_mexendo_durante_o_atraso_recusa_com_valor_mudou()
    {
        var bilhete = ApostaAoVivoAceita();
        var cashout = Cashout();
        var cot = cashout.Cotar(bilhete, _cliente.Value)!;
        _espera.Durante = () => MudarOdd("fla-cor:1x2:casa", 1.40m);

        var r = cashout.Executar(bilhete, _cliente.Value, cot.Valor!.Value, cot.Versao);

        r!.Executado.Should().BeFalse();
        r.Motivo.Should().Be(CashoutService.MotivoValorMudou);
        r.NovaCotacao!.Valor.Should().NotBe(cot.Valor);
    }

    [Fact]
    public void Cashout_ao_vivo_com_mercado_suspenso_fica_indisponivel()
    {
        var bilhete = ApostaAoVivoAceita();
        Suspender("fla-cor:1x2");

        var cot = Cashout().Cotar(bilhete, _cliente.Value)!;

        cot.Disponivel.Should().BeFalse();
        cot.Motivo.Should().Be("mercado suspenso");
    }

    [Fact]
    public void Mercado_pre_jogo_de_jogo_ao_vivo_continua_recusando_pelo_inicio()
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");
        var odd = Odd("fla-cor:dupla_chance:1x");

        var r = _aceitacao.Apostar(Aposta("req-1", ("fla-cor:dupla_chance:1x", odd)));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be("jogo já começou");
        _espera.Esperas.Should().BeEmpty();
    }

    [Fact]
    public void Aposta_so_pre_jogo_nao_espera()
    {
        var r = _aceitacao.Apostar(Aposta("req-1", ("pal-sao:1x2:casa", 2.10m)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        _espera.Esperas.Should().BeEmpty();
    }

    [Fact]
    public void Multipla_com_selecao_ao_vivo_e_pre_jogo_reconfere_so_a_ao_vivo_e_aceita()
    {
        PorAoVivo("fla-cor", "fla-cor:1x2");

        var r = _aceitacao.Apostar(Aposta("req-1", ("fla-cor:1x2:casa", 1.85m), ("pal-sao:ambas_marcam:sim", 2.00m)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(3.70m);
        _espera.Esperas.Should().ContainSingle();
    }

    // ---------- motor do simulador ----------

    // Duracao longa: nos testes de movimento/evento nenhum jogo encerra (o encerrador tem os proprios testes).
    private static readonly SimuladorAoVivoOpcoes OpcoesPadrao = new() { DuracaoMinSegundos = 100_000, DuracaoMaxSegundos = 100_000 };

    private MotorAoVivo Motor(int semente = 7) => new(_book, new Random(semente), OpcoesPadrao);

    [Fact]
    public void Motor_poe_os_primeiros_jogos_ao_vivo_com_os_mercados_in_play_menos_os_derivados()
    {
        var motor = Motor();
        motor.Passo(_relogio.Agora);

        var aoVivo = _book.Listar().Where(j => j.Jogo.Status == FixtureStatus.Live).ToList();
        aoVivo.Select(j => j.Jogo.Id.Value).Should().BeEquivalentTo("fla-cor", "pal-sao");
        aoVivo.Should().OnlyContain(j => j.Jogo.Inicio < _relogio.Agora);
        foreach (var j in aoVivo)
        {
            j.Mercados.Where(m => m.Mercado.Tipo != "dupla_chance").Should().OnlyContain(m => m.Mercado.AoVivo && m.Aberto);
            j.Mercados.Single(m => m.Mercado.Tipo == "dupla_chance").Aberto.Should().BeFalse();
        }
        // Os outros seguem pre-jogo, abertos.
        _book.Listar().Where(j => j.Jogo.Status != FixtureStatus.Live)
            .SelectMany(j => j.Mercados).Should().OnlyContain(m => !m.Mercado.AoVivo && m.Aberto);
    }

    [Fact]
    public void Deslocar_encurta_o_alvo_alonga_os_outros_e_mantem_a_margem()
    {
        var m = Mercado("fla-cor:1x2");
        var antes = m.Selecoes.Select(s => s.Preco!).ToList();

        var novos = MotorAoVivo.Deslocar(m, alvo: 0, forca: 0.03, _relogio.Agora);

        var porId = novos.ToDictionary(p => p.SelectionId.Value);
        porId["fla-cor:1x2:casa"].Odd.Should().BeLessThan(antes[0].Odd);
        porId["fla-cor:1x2:empate"].Odd.Should().BeGreaterThan(antes[1].Odd);
        porId["fla-cor:1x2:fora"].Odd.Should().BeGreaterThan(antes[2].Odd);
        novos.Should().OnlyContain(p => p.Version == 2 && p.Estado == PriceState.Open);

        static double Margem(IEnumerable<decimal> odds) => odds.Sum(o => 1 / (double)o);
        Margem(novos.Select(p => p.Odd)).Should().BeApproximately(Margem(antes.Select(p => p.Odd)), 0.005);
    }

    [Fact]
    public void Deslocar_nunca_passa_da_odd_minima()
    {
        var m = Mercado("fla-cor:total_gols_1.5");

        var novos = MotorAoVivo.Deslocar(m, alvo: 0, forca: 5.0, _relogio.Agora);

        novos.Should().OnlyContain(p => p.Odd >= MotorAoVivo.OddMinima);
    }

    [Fact]
    public void Motor_simulado_por_dez_minutos_move_odds_suspende_e_reabre_dentro_dos_limites()
    {
        var motor = Motor(semente: 42);
        var deltas = new List<MudancasBook>();
        _book.Mudou += deltas.Add;

        // Por jogo ao vivo: quando o 1x2 fechou e reabriu.
        var fechadoDesde = new Dictionary<string, DateTimeOffset>();
        var suspensoes = new List<TimeSpan>();
        var inicio = _relogio.Agora;
        for (var t = 0; t <= 600; t++)
        {
            _relogio.Agora = inicio.AddSeconds(t);
            motor.Passo(_relogio.Agora);
            foreach (var j in new[] { "fla-cor", "pal-sao" })
            {
                var aberto = _book.MercadoAberto(new MarketId($"{j}:1x2"));
                if (!aberto && !fechadoDesde.ContainsKey(j)) fechadoDesde[j] = _relogio.Agora;
                if (aberto && fechadoDesde.Remove(j, out var desde)) suspensoes.Add(_relogio.Agora - desde);
            }

            // Coerencia o tempo todo: odd > 1.01 e 1x2 com a margem da casa (soma das probabilidades > 1).
            foreach (var m in _book.Listar().Take(2).SelectMany(x => x.Mercados).Where(x => x.Mercado.AoVivo))
            {
                m.Selecoes.Should().OnlyContain(s => s.Preco!.Odd >= MotorAoVivo.OddMinima);
                m.Selecoes.Sum(s => 1 / (double)s.Preco!.Odd).Should().BeGreaterThan(1.0);
            }
        }

        // 10 min com evento a cada 30-90s: varias suspensoes por jogo, cada uma de 8-12s (passo de 1s).
        suspensoes.Count.Should().BeGreaterThanOrEqualTo(10);
        suspensoes.Should().OnlyContain(d => d >= TimeSpan.FromSeconds(8) && d <= TimeSpan.FromSeconds(13));
        // Movimento: varios deltas so de preco, e so em jogos ao vivo.
        var soPreco = deltas.Where(d => d.Selecoes.Count > 0 && d.Mercados.Count == 0).ToList();
        soPreco.Count.Should().BeGreaterThan(100);
        soPreco.SelectMany(d => d.Selecoes).Select(s => s.Jogo.Value).Distinct()
            .Should().BeSubsetOf(["fla-cor", "pal-sao"]);
        // Os pre-jogo nao mexeram.
        _book.ObterPreco(new SelectionId("gre-int:1x2:casa"))!.Version.Should().Be(1);
    }

    [Fact]
    public void Gol_do_mandante_reabre_com_o_mandante_mais_curto()
    {
        // Eventos sempre gol do mandante: forca o caminho do gol sem depender da sorte.
        var op = new SimuladorAoVivoOpcoes { Jogos = 1, MovimentoMinSegundos = 1000, MovimentoMaxSegundos = 1000,
            EventoMinSegundos = 5, EventoMaxSegundos = 5, SuspensaoMinSegundos = 10, SuspensaoMaxSegundos = 10,
            DuracaoMinSegundos = 100_000, DuracaoMaxSegundos = 100_000 };
        var motor = new MotorAoVivo(_book, new SorteFixa(0.1), op);
        var inicio = _relogio.Agora;
        motor.Passo(inicio);
        var casaAntes = Odd("fla-cor:1x2:casa");
        var maisAntes = Odd("fla-cor:total_gols_2.5:mais");

        motor.Passo(inicio.AddSeconds(5)); // evento: suspende
        _book.MercadoAberto(new MarketId("fla-cor:1x2")).Should().BeFalse();
        _book.MercadoAberto(new MarketId("fla-cor:total_gols_2.5")).Should().BeFalse();

        motor.Passo(inicio.AddSeconds(14));
        _book.MercadoAberto(new MarketId("fla-cor:1x2")).Should().BeFalse("reabre so depois de 10s");

        _relogio.Agora = inicio.AddSeconds(15);
        motor.Passo(_relogio.Agora); // reabre deslocado
        _book.MercadoAberto(new MarketId("fla-cor:1x2")).Should().BeTrue();
        Odd("fla-cor:1x2:casa").Should().BeLessThan(casaAntes);
        Odd("fla-cor:total_gols_2.5:mais").Should().BeLessThan(maisAntes);
    }

    [Fact]
    public async Task Motor_marca_de_novo_se_um_lote_do_feed_desfaz_o_ao_vivo()
    {
        var motor = Motor();
        motor.Passo(_relogio.Agora);
        await _atualizador.AtualizarPrecosAsync(); // feed manda "agendado" de novo

        Jogo("fla-cor").Jogo.Status.Should().Be(FixtureStatus.Scheduled);
        motor.Passo(_relogio.Agora.AddSeconds(1));

        Jogo("fla-cor").Jogo.Status.Should().Be(FixtureStatus.Live);
        Mercado("fla-cor:1x2").Mercado.AoVivo.Should().BeTrue();
    }

    [Fact]
    public void Jogo_ao_vivo_ganha_um_handicap_de_linha_de_quarto()
    {
        var motor = new MotorAoVivo(_book, new Random(1), new SimuladorAoVivoOpcoes { Jogos = 1 }, _ => { });
        motor.Passo(_relogio.Agora);

        var q = Mercado($"fla-cor:{MotorAoVivo.TipoLinhaDeQuarto}");
        q.Mercado.Tipo.Should().Be("handicap_-0.75");
        q.Selecoes.Select(s => s.Selecao.Id.Value).Should().BeEquivalentTo("fla-cor:handicap_-0.75:casa", "fla-cor:handicap_-0.75:fora");
        q.Selecoes.Should().OnlyContain(s => s.Preco != null && s.Preco.Odd > 1m);
    }

    [Fact]
    public void Encerrador_fecha_com_o_placar_dos_gols_simulados_e_poe_o_proximo_ao_vivo()
    {
        // Sorte fixa: todo evento e gol do mandante. Evento a cada 5s, suspensao de 10s, 40s ao vivo.
        var op = new SimuladorAoVivoOpcoes { Jogos = 1, MovimentoMinSegundos = 1000, MovimentoMaxSegundos = 1000,
            EventoMinSegundos = 5, EventoMaxSegundos = 5, SuspensaoMinSegundos = 10, SuspensaoMaxSegundos = 10,
            DuracaoMinSegundos = 40, DuracaoMaxSegundos = 40 };
        var fins = new List<JogoEncerrado>();
        var motor = new MotorAoVivo(_book, new SorteFixa(0.1), op, fins.Add);
        var inicio = _relogio.Agora;

        for (var t = 0; t <= 60; t++)
        {
            _relogio.Agora = inicio.AddSeconds(t);
            motor.Passo(_relogio.Agora);
        }

        // Gols reabrem em t15, t30 e t45; o fim (t40) espera a reabertura de t45: encerra em t46 com 3-0.
        var fim = fins.Should().ContainSingle().Subject;
        fim.Should().Be(new JogoEncerrado(new FixtureId("fla-cor"), 3, 0, StatusEncerramento.Encerrado, EncerradoEm: inicio.AddSeconds(46)));
        // Encerrado sai do book e do cache do SSE: o payload nao cresce.
        _book.Listar().Should().NotContain(j => j.Jogo.Id.Value == "fla-cor");
        motor.JogosEncerrados.Should().Equal(new FixtureId("fla-cor"));
        // O lugar foi para o proximo agendado.
        Jogo("pal-sao").Jogo.Status.Should().Be(FixtureStatus.Live);
        motor.JogosAoVivo.Should().Equal(new FixtureId("pal-sao"));
    }

    /// <summary>Random que sempre devolve o mesmo NextDouble (e Next proporcional).</summary>
    private sealed class SorteFixa(double valor) : Random
    {
        public override double NextDouble() => valor;
        protected override double Sample() => valor;
        public override int Next(int minValue, int maxValue) => minValue + (int)((maxValue - minValue) * valor);
        public override int Next(int maxValue) => (int)(maxValue * valor);
    }

    // ---------- registro: invariante do DI ----------

    private static bool TemSimulador(Dictionary<string, string?> valores)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        new IngestaoModule().RegistrarServicos(services, new ConfigurationBuilder().AddInMemoryCollection(valores).Build());
        return services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SimuladorAoVivo));
    }

    [Fact]
    public void Simulador_ao_vivo_so_existe_com_feed_simulado_e_a_flag_ligada()
    {
        TemSimulador(new() { ["Feed:Fonte"] = "simulado", ["Feed:SimularAoVivo"] = "true" }).Should().BeTrue();
        TemSimulador(new() { ["Feed:SimularAoVivo"] = "true" }).Should().BeTrue("sem Fonte = simulado");
        TemSimulador(new() { ["Feed:Fonte"] = "simulado", ["Feed:SimularAoVivo"] = "false" }).Should().BeFalse();
        TemSimulador(new() { ["Feed:Fonte"] = "simulado" }).Should().BeFalse("a flag e desligada por padrao");
    }

    [Theory]
    [InlineData("theoddsapi")]
    [InlineData("apifootball")]
    public void Simulador_ao_vivo_nunca_existe_com_feed_real(string fonte)
    {
        TemSimulador(new() { ["Feed:Fonte"] = fonte, ["Feed:SimularAoVivo"] = "true" }).Should().BeFalse();
    }
}
