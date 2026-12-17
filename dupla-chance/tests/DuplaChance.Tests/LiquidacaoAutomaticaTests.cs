using DuplaChance.Carteira;
using DuplaChance.Ingestao;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Liquidacao automatica por fim de jogo: bilhetes nascem pelo aceite real (price book do feed simulado,
// ids "{jogo}:{tipo}:{opcao}"), carteira real; o fim de jogo chega como JogoEncerrado.
// Todo teste parte de R$ 500 liberados.
public sealed class LiquidacaoAutomaticaTests : IAsyncLifetime, IDisposable
{
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly RelogioFixo _relogio = new(DateTimeOffset.UtcNow);
    private readonly PriceBook _book;
    private readonly AtualizadorPrecos _atualizador;
    private readonly WalletService _carteira;
    private readonly BetAcceptanceService _aceitacao;
    private readonly AuditoriaFalsa _auditoria = new();
    private readonly BarramentoBilhetes _barramento = new();
    private readonly LiquidacaoService _liquidacao;
    private readonly ClientId _cliente = new(Guid.NewGuid());
    private int _requisicao;

    public LiquidacaoAutomaticaTests()
    {
        _book = new PriceBook(_relogio);
        _atualizador = new AtualizadorPrecos(new FeedSimulado(_relogio), _book, _relogio);
        _carteira = new WalletService(_bancoCarteira.Db);
        _aceitacao = new BetAcceptanceService(
            _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), new PriceBookOddsPort(_book, new AjusteOddsFixo()),
            new RiskEvaluator(Options.Create(new ParametrosRisco())), _carteira, _relogio);
        _liquidacao = new LiquidacaoService(_bancoBilhetes.Db, _carteira, _auditoria, barramento: _barramento);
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

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;
    private int Premios() => _bancoCarteira.Db.Lancamentos.Count(x => x.ClientId == _cliente.Value && x.Tipo == LedgerType.Premio);

    private Bilhete Bilhete(Guid id)
    {
        _bancoBilhetes.Db.ChangeTracker.Clear();
        return _bancoBilhetes.Db.Bilhetes.Include(b => b.Selecoes).Single(b => b.Id == id);
    }

    private decimal Odd(string selecao) => _book.ObterPreco(new SelectionId(selecao))!.Odd;

    /// <summary>Aposta aceita (odd vigente do book) nas selecoes dadas; devolve o bilhete.</summary>
    private Guid Apostar(decimal valor, params string[] selecoes)
    {
        var r = _aceitacao.Apostar(new BetSlipInput(
            _cliente,
            selecoes.Length == 1 ? BetType.Simples : BetType.Multipla,
            selecoes.Select(s => new BetSelectionInput(
                new FixtureId(s.Split(':')[0]), new MarketId(string.Join(':', s.Split(':')[..2])),
                new SelectionId(s), Odd(s), 1)).ToList(),
            new Money(valor),
            $"req-{++_requisicao}"));
        r.Status.Should().Be(PlacementStatus.Aceita, r.Motivo);
        return r.BetId!.Value.Value;
    }

    private LiquidacaoJogoResultado Encerrar(string jogo, int casa, int fora,
        StatusEncerramento status = StatusEncerramento.Encerrado, params string[] mercadosAnulados)
        => _liquidacao.LiquidarJogo(new JogoEncerrado(new FixtureId(jogo), casa, fora, status,
            mercadosAnulados.Length == 0 ? null : mercadosAnulados.Select(m => new MarketId(m)).ToList()), _relogio.Agora);

    // ---------- simples ----------

    [Fact]
    public void Simples_ganha_credita_stake_vezes_odd_travada()
    {
        var id = Apostar(100m, "fla-cor:1x2:casa"); // 1.85
        Saldo().Should().Be(400m);

        var r = Encerrar("fla-cor", 2, 1);

        r.BilhetesLiquidados.Should().ContainSingle(b => b.BilheteId == id && b.Status == StatusBilhete.Ganho && b.PremioCreditado == 185m);
        Saldo().Should().Be(585m);
        var b = Bilhete(id);
        b.Status.Should().Be(StatusBilhete.Ganho);
        b.ValorPago.Should().Be(185m);
        b.LiquidadoEm.Should().BeCloseTo(_relogio.Agora, TimeSpan.FromMilliseconds(1)); // SQLite de teste grava em ms
        b.Selecoes.Single().Resultado.Should().Be(SettlementResult.Won);
        (b.Selecoes.Single().PlacarCasa, b.Selecoes.Single().PlacarFora).Should().Be((2, 1));
    }

    [Fact]
    public void A_odd_travada_no_aceite_vale_mesmo_que_o_book_mude_depois()
    {
        var id = Apostar(100m, "fla-cor:1x2:casa"); // 1.85 no aceite
        var p = _book.ObterPreco(new SelectionId("fla-cor:1x2:casa"))!;
        _book.Atualizar(new LoteOdds([], [], [], [p with { Odd = 3.00m, Version = 9 }]), _relogio.Agora);

        Encerrar("fla-cor", 1, 0);

        Bilhete(id).ValorPago.Should().Be(185m);
    }

    [Fact]
    public void Simples_perdida_nao_credita()
    {
        var id = Apostar(100m, "fla-cor:1x2:casa");

        Encerrar("fla-cor", 0, 1);

        Bilhete(id).Status.Should().Be(StatusBilhete.Perdido);
        Bilhete(id).ValorPago.Should().Be(0m);
        Saldo().Should().Be(400m);
        Premios().Should().Be(0);
    }

    [Fact]
    public void Push_no_total_devolve_o_stake()
    {
        // Linha inteira nao existe no simulado: grava direto o mercado no book para apostar nele.
        var mercado = new Market(new MarketId("fla-cor:total_gols_2.0"), new FixtureId("fla-cor"), "total_gols_2.0", "Total 2.0", PriceState.Open);
        _book.Atualizar(new LoteOdds([], [mercado],
            [new Selection(new SelectionId("fla-cor:total_gols_2.0:mais"), mercado.Id, "Mais de 2.0")],
            [new Price(new SelectionId("fla-cor:total_gols_2.0:mais"), 1.70m, PriceState.Open, 1, _relogio.Agora)]), _relogio.Agora);
        var id = Apostar(50m, "fla-cor:total_gols_2.0:mais");

        Encerrar("fla-cor", 1, 1);

        Bilhete(id).Status.Should().Be(StatusBilhete.Devolvido);
        Bilhete(id).ValorPago.Should().Be(50m);
        Saldo().Should().Be(500m);
    }

    // ---------- idempotencia ----------

    [Fact]
    public void Liquidar_o_mesmo_jogo_duas_vezes_credita_uma_vez_so()
    {
        var id = Apostar(100m, "fla-cor:1x2:casa");

        var primeira = Encerrar("fla-cor", 2, 0);
        var segunda = Encerrar("fla-cor", 2, 0);

        primeira.BilhetesLiquidados.Should().ContainSingle();
        segunda.BilhetesLiquidados.Should().BeEmpty();
        segunda.SelecoesApuradas.Should().Be(0);
        Saldo().Should().Be(585m);
        Premios().Should().Be(1);
        _auditoria.Eventos.Should().ContainSingle(e => e.BilheteId == id);
    }

    [Fact]
    public void Segundo_evento_com_outro_placar_nao_muda_o_que_ja_foi_liquidado()
    {
        var id = Apostar(100m, "fla-cor:1x2:casa");
        Encerrar("fla-cor", 2, 0);

        Encerrar("fla-cor", 0, 3); // correcao tardia: ignorada (liquidacao e uma vez so)

        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Saldo().Should().Be(585m);
    }

    [Fact]
    public async Task Fins_de_jogo_concorrentes_creditam_uma_vez_so()
    {
        var id = Apostar(100m, "fla-cor:1x2:casa");
        var trava = new TravaLiquidacao();

        // Dois servicos (dois escopos, dois DbContexts sobre o mesmo banco), mesma trava.
        var tarefas = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            using var db = _bancoBilhetes.NovoContexto();
            using var dbCarteira = _bancoCarteira.NovoContexto();
            new LiquidacaoService(db, new WalletService(dbCarteira), trava: trava)
                .LiquidarJogo(new JogoEncerrado(new FixtureId("fla-cor"), 1, 0, StatusEncerramento.Encerrado), _relogio.Agora);
        }));
        await Task.WhenAll(tarefas);

        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Premios().Should().Be(1);
        Saldo().Should().Be(585m);
    }

    // ---------- multipla ----------

    [Fact]
    public void Multipla_espera_o_ultimo_jogo_e_paga_o_produto()
    {
        var id = Apostar(10m, "fla-cor:1x2:casa", "pal-sao:ambas_marcam:sim"); // 1.85 x 2.00

        Encerrar("fla-cor", 1, 0).BilhetesLiquidados.Should().BeEmpty();
        var aberto = Bilhete(id);
        aberto.Status.Should().Be(StatusBilhete.Aberto);
        aberto.Selecoes.Single(s => s.FixtureId == "fla-cor").Resultado.Should().Be(SettlementResult.Won);
        aberto.Selecoes.Single(s => s.FixtureId == "pal-sao").Resultado.Should().BeNull();

        Encerrar("pal-sao", 1, 1);

        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(id).ValorPago.Should().Be(37m);
        Saldo().Should().Be(527m);
    }

    [Fact]
    public void Multipla_com_uma_perna_perdida_zera_na_hora()
    {
        var id = Apostar(10m, "fla-cor:1x2:casa", "pal-sao:ambas_marcam:sim");

        Encerrar("fla-cor", 0, 2);

        Bilhete(id).Status.Should().Be(StatusBilhete.Perdido);
        Saldo().Should().Be(490m);

        // A outra perna ainda e apurada quando o jogo dela termina (para a tela), sem mexer no dinheiro.
        Encerrar("pal-sao", 1, 1).BilhetesLiquidados.Should().BeEmpty();
        Bilhete(id).Selecoes.Single(s => s.FixtureId == "pal-sao").Resultado.Should().Be(SettlementResult.Won);
        Bilhete(id).Status.Should().Be(StatusBilhete.Perdido);
        Premios().Should().Be(0);
    }

    [Fact]
    public void Multipla_com_perna_devolvida_vale_fator_1()
    {
        var id = Apostar(10m, "fla-cor:1x2:casa", "pal-sao:ambas_marcam:sim");

        Encerrar("fla-cor", 2, 0);
        Encerrar("pal-sao", 0, 0, StatusEncerramento.Cancelado);

        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(id).ValorPago.Should().Be(18.50m); // 10 x 1.85 x 1
        Saldo().Should().Be(508.50m);
    }

    // ---------- void ----------

    [Theory]
    [InlineData(StatusEncerramento.Cancelado)]
    [InlineData(StatusEncerramento.Abandonado)]
    public void Jogo_cancelado_ou_abandonado_devolve_o_stake_de_todas_as_selecoes(StatusEncerramento status)
    {
        var a = Apostar(100m, "fla-cor:1x2:casa");
        var b = Apostar(50m, "fla-cor:total_gols_2.5:mais");
        var c = Apostar(25m, "fla-cor:ambas_marcam:nao");

        // Placar "2-0" na hora do abandono nao importa: tudo devolvido.
        Encerrar("fla-cor", 2, 0, status);

        foreach (var (id, stake) in new[] { (a, 100m), (b, 50m), (c, 25m) })
        {
            Bilhete(id).Status.Should().Be(StatusBilhete.Devolvido);
            Bilhete(id).ValorPago.Should().Be(stake);
            Bilhete(id).Selecoes.Single().Resultado.Should().Be(SettlementResult.Void);
            Bilhete(id).Selecoes.Single().FatorDevolucao.Should().Be(1m);
        }
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Mercado_anulado_pela_fonte_devolve_so_aquele_mercado()
    {
        var anulado = Apostar(100m, "fla-cor:total_gols_2.5:mais");
        var valido = Apostar(100m, "fla-cor:1x2:casa");

        Encerrar("fla-cor", 3, 0, StatusEncerramento.Encerrado, "fla-cor:total_gols_2.5");

        Bilhete(anulado).Status.Should().Be(StatusBilhete.Devolvido);
        Bilhete(valido).Status.Should().Be(StatusBilhete.Ganho);
        Saldo().Should().Be(300m + 100m + 185m);
    }

    // Mercados de tempo: com o intervalo no fim de jogo, liquidam pelo placar de cada periodo (e o intervalo fica gravado).
    [Fact]
    public void Mercado_de_tempo_liquida_pelo_intervalo_e_final()
    {
        var primeiro = Apostar(100m, MercadoExtra("fla-cor", "primeiro_tempo_1x2", "casa", 2.80m).Value);
        var segundo = Apostar(100m, MercadoExtra("fla-cor", "segundo_tempo_1x2", "fora", 3.50m).Value);
        var ambos = Apostar(100m, MercadoExtra("fla-cor", "tempos_gol_em_ambos", "sim", 2.20m).Value);

        // Intervalo 1-0, final 1-2: o mandante venceu o 1o tempo e o visitante o 2o (0-2).
        _liquidacao.LiquidarJogo(new JogoEncerrado(new FixtureId("fla-cor"), 1, 2, StatusEncerramento.Encerrado,
            IntervaloCasa: 1, IntervaloFora: 0), _relogio.Agora);

        Bilhete(primeiro).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(segundo).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(ambos).Status.Should().Be(StatusBilhete.Ganho);
        _bancoBilhetes.Db.ResultadosJogo.Single(r => r.JogoId == "fla-cor")
            .Should().Match<ResultadoJogo>(r => r.IntervaloCasa == 1 && r.IntervaloFora == 0);
    }

    [Fact]
    public void Mercado_de_tempo_sem_intervalo_fica_aguardando_manual()
    {
        var id = Apostar(100m, MercadoExtra("fla-cor", "primeiro_tempo_total_0.5", "mais", 1.40m).Value);

        Encerrar("fla-cor", 2, 0); // fonte sem o placar do intervalo

        var b = Bilhete(id);
        b.Status.Should().Be(StatusBilhete.Aberto);
        b.Selecoes.Single().AguardandoManual.Should().BeTrue();
    }

    private SelectionId MercadoExtra(string jogo, string tipo, string opcao, decimal odd)
    {
        var mercado = new Market(new MarketId($"{jogo}:{tipo}"), new FixtureId(jogo), tipo, tipo, PriceState.Open);
        var sel = new SelectionId($"{jogo}:{tipo}:{opcao}");
        _book.Atualizar(new LoteOdds([], [mercado], [new Selection(sel, mercado.Id, opcao)],
            [new Price(sel, odd, PriceState.Open, 1, _relogio.Agora)]), _relogio.Agora);
        return sel;
    }

    private Money Semana() => new BilheteConsulta(_bancoBilhetes.Db)
        .ResultadoLiquidado(_cliente, _relogio.Agora.AddDays(-1), _relogio.Agora.AddDays(1));

    private List<LedgerType> Creditos() => _bancoCarteira.Db.Lancamentos
        .Where(x => x.ClientId == _cliente.Value && x.Valor > 0 && x.Tipo != LedgerType.CreditoLiberado)
        .OrderBy(x => x.Id).Select(x => x.Tipo).ToList();

    // ---------- linha de quarto: duas metades ----------

    [Theory]
    // handicap -0.75 = metades -0.5 e -1.0, odd 1.90, stake 100
    [InlineData("handicap_-0.75", "casa", 2, 0, StatusBilhete.Ganho, 190.00)]  // ganha + ganha
    [InlineData("handicap_-0.75", "casa", 1, 0, StatusBilhete.Ganho, 145.00)]  // ganha + devolve: 100 x (1.90 + 1) / 2
    [InlineData("handicap_-0.75", "casa", 1, 1, StatusBilhete.Perdido, 0.00)]  // perde + perde
    [InlineData("handicap_-0.75", "fora", 1, 0, StatusBilhete.Perdido, 50.00)] // +0.75: +0.5 perde, +1.0 devolve
    [InlineData("total_gols_2.25", "mais", 2, 0, StatusBilhete.Perdido, 50.00)] // 2.0 devolve + 2.5 perde
    [InlineData("total_gols_2.25", "menos", 2, 0, StatusBilhete.Ganho, 145.00)] // 2.0 devolve + 2.5 ganha
    public void Linha_de_quarto_paga_o_retorno_fracionado_e_entra_no_fechamento(
        string tipo, string opcao, int casa, int fora, StatusBilhete status, double esperado)
    {
        var sel = MercadoExtra("fla-cor", tipo, opcao, 1.90m);
        var id = Apostar(100m, sel.Value);
        var retorno = (decimal)esperado;

        Encerrar("fla-cor", casa, fora);

        var b = Bilhete(id);
        b.Status.Should().Be(status);
        b.ValorPago.Should().Be(retorno);
        b.Selecoes.Single().Linha.Should().Be(AvaliadorMercado.LinhaDoTipo(tipo));
        Saldo().Should().Be(400m + retorno);
        Semana().Should().Be(new Money(retorno - 100m));
        // Pelo retorno contra o stake: acima = "Premio" (inclui meio ganho); abaixo = "Liquidacao".
        Creditos().Should().Equal(retorno switch
        {
            0m => [],
            > 100m => [LedgerType.Premio],
            _ => [LedgerType.Liquidacao],
        });
    }

    [Fact]
    public void Ponta_a_ponta_linha_de_quarto_meio_ganha_saldo_e_resultado_semanal()
    {
        var sel = MercadoExtra("fla-cor", "handicap_-0.75", "casa", 2.10m);
        Saldo().Should().Be(500m);
        var id = Apostar(100m, sel.Value);
        Saldo().Should().Be(400m);

        var r = Encerrar("fla-cor", 1, 0); // -0.5 ganha (210), -1.0 devolve (100): (210 + 100) / 2 = 155

        r.BilhetesLiquidados.Should().ContainSingle(x => x.BilheteId == id && x.PremioCreditado == 155m);
        Bilhete(id).Selecoes.Single().Resultado.Should().Be(SettlementResult.HalfWon);
        Bilhete(id).ValorPago.Should().Be(155m);
        Saldo().Should().Be(555m);
        Semana().Should().Be(new Money(55m));
    }

    // ---------- VOID: resultado zero ----------

    [Theory]
    [InlineData(StatusEncerramento.Cancelado)]
    [InlineData(StatusEncerramento.Abandonado)]
    public void Aposta_anulada_devolve_a_carteira_e_o_resultado_semanal_e_zero(StatusEncerramento status)
    {
        var id = Apostar(100m, "pal-sao:1x2:casa");
        Saldo().Should().Be(400m);

        Encerrar("pal-sao", 0, 0, status);

        var b = Bilhete(id);
        b.Status.Should().Be(StatusBilhete.Devolvido);
        b.ValorPago.Should().Be(100m);
        Saldo().Should().Be(500m);
        Semana().Should().Be(Money.Zero);
        Creditos().Should().Equal(LedgerType.ApostaDevolvida);
    }

    // ---------- rotulo do credito no extrato, por desfecho ----------

    private List<(LedgerType Tipo, decimal Valor)> Extrato(Guid bilhete) => _bancoCarteira.Db.Lancamentos
        .Where(x => x.ClientId == _cliente.Value && x.IdempotencyKey.EndsWith(bilhete.ToString()))
        .OrderBy(x => x.Id).Select(x => new { x.Tipo, x.Valor }).AsEnumerable().Select(x => (x.Tipo, x.Valor)).ToList();

    [Fact]
    public void Ganho_com_retorno_acima_do_stake_e_premio()
    {
        var id = Apostar(100m, "fla-cor:1x2:casa"); // 1.85
        Encerrar("fla-cor", 2, 1);
        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Extrato(id).Should().Equal((LedgerType.Aposta, -100m), (LedgerType.Premio, 185m));
    }

    [Fact]
    public void Meio_ganho_de_linha_de_quarto_e_premio()
    {
        var sel = MercadoExtra("fla-cor", "handicap_-0.75", "casa", 1.49m);
        var id = Apostar(100m, sel.Value);
        Encerrar("fla-cor", 1, 0); // -0.5 ganha, -1.0 devolve: 124,50
        Bilhete(id).Selecoes.Single().Resultado.Should().Be(SettlementResult.HalfWon);
        Extrato(id).Should().Equal((LedgerType.Aposta, -100m), (LedgerType.Premio, 124.50m)); // retorno > stake
    }

    [Fact]
    public void Meia_derrota_de_linha_de_quarto_e_liquidacao_e_nao_aposta_devolvida()
    {
        var sel = MercadoExtra("fla-cor", "handicap_-0.75", "fora", 1.90m); // fora +0.75
        var id = Apostar(100m, sel.Value);
        Encerrar("fla-cor", 1, 0); // +0.5 perde, +1.0 devolve: volta 50
        var b = Bilhete(id);
        b.Status.Should().Be(StatusBilhete.Perdido);
        b.Selecoes.Single().Resultado.Should().Be(SettlementResult.HalfLost);
        Extrato(id).Should().Equal((LedgerType.Aposta, -100m), (LedgerType.Liquidacao, 50m));
    }

    [Fact]
    public void Void_integral_e_aposta_devolvida()
    {
        var id = Apostar(100m, "pal-sao:1x2:casa");
        Encerrar("pal-sao", 0, 0, StatusEncerramento.Abandonado);
        Bilhete(id).Status.Should().Be(StatusBilhete.Devolvido);
        Extrato(id).Should().Equal((LedgerType.Aposta, -100m), (LedgerType.ApostaDevolvida, 100m));
    }

    [Fact]
    public void Perdido_sem_retorno_nao_tem_credito_so_o_debito_da_aposta()
    {
        var id = Apostar(100m, "fla-cor:1x2:fora");
        Encerrar("fla-cor", 2, 1);
        Bilhete(id).Status.Should().Be(StatusBilhete.Perdido);
        Extrato(id).Should().Equal((LedgerType.Aposta, -100m));
    }

    [Fact]
    public void Multipla_com_perna_anulada_e_as_outras_ganhas_e_premio()
    {
        var id = Apostar(10m, "fla-cor:1x2:casa", "pal-sao:1x2:casa"); // 1.85 x (anulada = 1)
        Encerrar("fla-cor", 1, 0);
        Encerrar("pal-sao", 0, 0, StatusEncerramento.Cancelado);
        Extrato(id).Should().Equal((LedgerType.Aposta, -10m), (LedgerType.Premio, 18.50m));
    }

    [Theory]
    [InlineData(0, 100, null, CreditoLiquidacao.Nenhum)]
    [InlineData(185, 100, SettlementResult.Won, CreditoLiquidacao.Premio)]
    [InlineData(124.5, 100, SettlementResult.HalfWon, CreditoLiquidacao.Premio)]
    [InlineData(50, 100, SettlementResult.HalfLost, CreditoLiquidacao.Parcial)]
    [InlineData(100, 100, SettlementResult.Void, CreditoLiquidacao.Devolucao)]
    public void Tipo_do_credito_por_desfecho(double retorno, double stake, SettlementResult? perna, CreditoLiquidacao esperado)
        => LiquidacaoService.TipoCredito((decimal)retorno, (decimal)stake, [perna]).Should().Be(esperado);

    [Theory]
    // retorno == stake sem void puro: nao e "Aposta devolvida"
    [InlineData(SettlementResult.HalfWon, SettlementResult.HalfLost)] // meio ganho a 3.00 (x2) x meio perdido (x0.5)
    [InlineData(SettlementResult.Won, SettlementResult.HalfLost)]     // ganha a 2.00 (x2) x meio perdido (x0.5)
    [InlineData(SettlementResult.Void, SettlementResult.HalfWon)]     // (nao ocorre: meio ganho > 1), mas o ramo exige void puro
    public void Retorno_igual_ao_stake_com_meia_perna_e_liquidacao_nao_aposta_devolvida(SettlementResult a, SettlementResult b)
        => LiquidacaoService.TipoCredito(100m, 100m, [a, b]).Should().Be(CreditoLiquidacao.Parcial);

    [Fact]
    public void Retorno_igual_ao_stake_com_todas_as_pernas_anuladas_e_aposta_devolvida()
        => LiquidacaoService.TipoCredito(10m, 10m, [SettlementResult.Void, SettlementResult.Void])
            .Should().Be(CreditoLiquidacao.Devolucao);

    [Fact]
    public void Multipla_ganha_a_2_com_meia_derrota_volta_o_stake_e_sai_como_liquidacao()
    {
        // Ponta a ponta: 10 x 2.00 x 0.5 = 10 (= stake), mas nenhuma perna foi anulada.
        var ganha = MercadoExtra("pal-sao", "vencedor", "casa", 2.00m);
        var meiaDerrota = MercadoExtra("fla-cor", "handicap_-0.75", "fora", 1.90m);
        var id = Apostar(10m, ganha.Value, meiaDerrota.Value);

        Encerrar("pal-sao", 1, 0);
        Encerrar("fla-cor", 1, 0); // fora +0.75: +0.5 perde, +1.0 devolve

        var b = Bilhete(id);
        b.ValorPago.Should().Be(10m);                          // retorno = stake
        b.Status.Should().Be(StatusBilhete.Ganho);             // apurado, nao anulado: nao e "Devolvido"
        b.Selecoes.Select(s => s.Resultado).Should().BeEquivalentTo(new SettlementResult?[] { SettlementResult.Won, SettlementResult.HalfLost });
        Extrato(id).Should().Equal((LedgerType.Aposta, -10m), (LedgerType.Liquidacao, 10m)); // rotulo nao muda
        b.ResultadoCasa.Should().Be(0m);                       // GGR 0
        Semana().Should().Be(Money.Zero);                      // resultado do cliente 0
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Extrato_distingue_premio_de_aposta_devolvida()
    {
        var ganha = Apostar(100m, "fla-cor:1x2:casa");
        var anulada = Apostar(30m, "pal-sao:1x2:casa");

        Encerrar("fla-cor", 1, 0);
        Encerrar("pal-sao", 0, 0, StatusEncerramento.Cancelado);

        var lancamentos = _bancoCarteira.Db.Lancamentos.Where(x => x.ClientId == _cliente.Value).ToList();
        lancamentos.Should().ContainSingle(x => x.Tipo == LedgerType.Premio && x.Valor == 185m && x.IdempotencyKey == $"premio:{ganha}");
        lancamentos.Should().ContainSingle(x => x.Tipo == LedgerType.ApostaDevolvida && x.Valor == 30m && x.IdempotencyKey == $"premio:{anulada}");
    }

    // ---------- mercado desconhecido: liquidacao manual ----------

    [Fact]
    public void Mercado_desconhecido_fica_aguardando_liquidacao_manual_sem_devolver()
    {
        var sel = MercadoExtra("fla-cor", "escanteios_9.5", "mais", 1.90m);
        var id = Apostar(100m, sel.Value);

        Encerrar("fla-cor", 2, 0);
        Encerrar("fla-cor", 2, 0);          // evento repetido
        _liquidacao.Reconciliar(_relogio.Agora); // e a varredura

        var b = Bilhete(id);
        b.Status.Should().Be(StatusBilhete.Aberto);
        b.Selecoes.Single().AguardandoManual.Should().BeTrue();
        b.Selecoes.Single().Resultado.Should().BeNull();
        (b.Selecoes.Single().PlacarCasa, b.Selecoes.Single().PlacarFora).Should().Be((2, 0));
        Saldo().Should().Be(400m);
        _auditoria.Eventos.Should().ContainSingle(e => e.Acao == AcaoAuditoria.LiquidacaoPendenteManual && e.BilheteId == id
            && e.Ator == Ator.Sistema && e.Detalhes["placar"] == "2-0" && e.Detalhes["selecao"] == sel.Value);

        // O gerente resolve pela rota manual de sempre.
        _liquidacao.LiquidarBilhete(id, new Dictionary<SelectionId, SettlementResult> { [sel] = SettlementResult.Won },
            _relogio.Agora, Ator.Sistema);

        b = Bilhete(id);
        b.Status.Should().Be(StatusBilhete.Ganho);
        b.ValorPago.Should().Be(190m);
        b.Selecoes.Single().AguardandoManual.Should().BeFalse();
        Saldo().Should().Be(590m);
    }

    [Fact]
    public void Multipla_com_perna_desconhecida_nao_liquida_as_outras_pernas_nem_o_bilhete()
    {
        var sel = MercadoExtra("fla-cor", "escanteios_9.5", "mais", 1.90m);
        var id = Apostar(10m, sel.Value, "pal-sao:1x2:casa");

        Encerrar("fla-cor", 2, 0);
        Encerrar("pal-sao", 1, 0);

        var b = Bilhete(id);
        b.Status.Should().Be(StatusBilhete.Aberto);
        b.Selecoes.Single(s => s.SelectionId == "pal-sao:1x2:casa").Resultado.Should().Be(SettlementResult.Won);
        Saldo().Should().Be(490m);
    }

    // ---------- reconciliacao duravel ----------

    [Fact]
    public void Reconciliacao_liquida_pelo_resultado_gravado_quando_o_evento_se_perde_e_so_uma_vez()
    {
        var id = Apostar(100m, "fla-cor:1x2:empate"); // 3.40
        var fim = new JogoEncerrado(new FixtureId("fla-cor"), 0, 0, StatusEncerramento.Encerrado, EncerradoEm: _relogio.Agora);

        _liquidacao.RegistrarResultado(fim, _relogio.Agora); // gravado; o evento em memoria "se perdeu"
        Bilhete(id).Status.Should().Be(StatusBilhete.Aberto);

        _liquidacao.Reconciliar(_relogio.Agora).Should().ContainSingle(r => r.BilhetesLiquidados.Count == 1);
        _liquidacao.Reconciliar(_relogio.Agora).Should().BeEmpty();
        Encerrar("fla-cor", 0, 0); // evento atrasado chega depois: nada a fazer

        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Saldo().Should().Be(740m);
        Premios().Should().Be(1);
    }

    [Fact]
    public void O_primeiro_resultado_gravado_vale()
    {
        var id = Apostar(100m, "fla-cor:1x2:casa");
        _liquidacao.RegistrarResultado(new JogoEncerrado(new FixtureId("fla-cor"), 2, 0, StatusEncerramento.Encerrado), _relogio.Agora);

        Encerrar("fla-cor", 0, 3); // placar divergente depois: vale o gravado (2-0)

        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        _bancoBilhetes.Db.ResultadosJogo.Single(r => r.JogoId == "fla-cor").PlacarCasa.Should().Be(2);
    }

    [Fact]
    public async Task Varredura_do_servico_liquida_o_evento_perdido_e_o_evento_tardio_nao_paga_de_novo()
    {
        var fonte = new FonteResultados();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => _bancoBilhetes.NovoContexto());
        services.AddScoped(_ => _bancoCarteira.NovoContexto());
        services.AddScoped<IWalletService>(sp => new WalletService(sp.GetRequiredService<CarteiraDbContext>()));
        services.AddSingleton<IRegistroAuditoria>(_auditoria);
        services.AddSingleton<TravaLiquidacao>();
        services.AddScoped<LiquidacaoService>();
        await using var sp = services.BuildServiceProvider();
        var servico = new LiquidacaoAutomatica(sp.GetRequiredService<IServiceScopeFactory>(), _relogio,
            sp.GetRequiredService<ILogger<LiquidacaoAutomatica>>(), fonte,
            Options.Create(new LiquidacaoOpcoes { ReconciliacaoHabilitada = false }));

        var id = Apostar(100m, "fla-cor:1x2:empate");
        fonte.Publicar(new JogoEncerrado(new FixtureId("fla-cor"), 0, 0, StatusEncerramento.Encerrado, EncerradoEm: _relogio.Agora));
        Bilhete(id).Status.Should().Be(StatusBilhete.Aberto); // fila ainda nao consumida (como num crash)

        servico.PassoReconciliacao();
        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);

        await servico.StartAsync(default); // agora a fila consome o evento antigo
        await Task.Delay(200);
        await servico.StopAsync(default);
        servico.PassoReconciliacao();

        Saldo().Should().Be(740m);
        Premios().Should().Be(1);
    }

    // ---------- bilhete autossuficiente ----------

    [Fact]
    public void Bilhete_congela_nomes_no_aceite_e_continua_legivel_depois_que_o_jogo_sai_do_book()
    {
        var id = Apostar(100m, "fla-cor:total_gols_2.5:mais");

        _book.RemoverJogo(new FixtureId("fla-cor")).Should().BeTrue();
        _book.ObterVinculo(new SelectionId("fla-cor:total_gols_2.5:mais")).Should().BeNull();

        var s = Bilhete(id).Selecoes.Single();
        (s.Mandante, s.Visitante).Should().Be(("Flamengo", "Corinthians"));
        s.Competicao.Should().NotBeNullOrWhiteSpace();
        s.NomeMercado.Should().Be("Total de gols 2.5");
        s.RotuloSelecao.Should().NotBeNullOrWhiteSpace();
        s.Linha.Should().Be(2.5m);
    }

    [Fact]
    public void Backfill_preenche_bilhete_antigo_pelo_book_e_deixa_nulo_o_que_o_book_nao_tem()
    {
        var antiga = new BilheteSelecao("fla-cor", "fla-cor:handicap_-0.75", "fla-cor:handicap_-0.75:casa", 1.9m, 1);
        var sumida = new BilheteSelecao("xxx-yyy", "xxx-yyy:1x2", "xxx-yyy:1x2:casa", 2m, 1);
        _bancoBilhetes.Db.Bilhetes.Add(new Bilhete(Guid.NewGuid(), _cliente.Value, "antigo", BetType.Multipla, 10m, 3.8m, 38m,
            false, null, _relogio.Agora, [antiga, sumida]));
        _bancoBilhetes.Db.SaveChanges();
        MercadoExtra("fla-cor", "handicap_-0.75", "casa", 1.90m);
        var semDescricao = new HashSet<long>();
        var porta = new PriceBookOddsPort(_book, new AjusteOddsFixo());

        DescricoesBilhetes.Preencher(_bancoBilhetes.Db, porta, semDescricao).Should().Be(1);

        _bancoBilhetes.Db.ChangeTracker.Clear();
        var a = _bancoBilhetes.Db.Set<BilheteSelecao>().Single(x => x.SelectionId == antiga.SelectionId);
        (a.Mandante, a.NomeMercado, a.Linha).Should().Be(("Flamengo", "handicap_-0.75", -0.75m));
        var z = _bancoBilhetes.Db.Set<BilheteSelecao>().Single(x => x.SelectionId == sumida.SelectionId);
        (z.Mandante, z.NomeMercado, z.Linha).Should().Be(((string?)null, (string?)null, (decimal?)null));
        semDescricao.Should().ContainSingle(); // nao tenta de novo a cada varredura
        DescricoesBilhetes.Preencher(_bancoBilhetes.Db, porta, semDescricao).Should().Be(0);
    }

    [Fact]
    public void Jogo_sem_bilhete_nao_faz_nada()
    {
        Apostar(100m, "fla-cor:1x2:casa");

        var r = Encerrar("liv-mci", 2, 2);

        r.SelecoesApuradas.Should().Be(0);
        r.BilhetesLiquidados.Should().BeEmpty();
        Saldo().Should().Be(400m);
    }

    // ---------- auditoria e tempo real ----------

    [Fact]
    public void Cada_liquidacao_e_auditada_pelo_sistema_com_resultado_e_valor_pago()
    {
        var id = Apostar(100m, "fla-cor:1x2:casa");

        Encerrar("fla-cor", 2, 1);

        var e = _auditoria.Eventos.Should().ContainSingle().Subject;
        e.Acao.Should().Be(AcaoAuditoria.BilheteLiquidado);
        e.Ator.Should().Be(Ator.Sistema);
        e.BilheteId.Should().Be(id);
        e.ClienteId.Should().Be(_cliente.Value);
        e.Detalhes["resultado"].Should().Be("Ganho");
        e.Detalhes["premioCreditado"].Should().Be("185.00");
        e.Detalhes["placar"].Should().Be("2-1");
        e.Detalhes["jogo"].Should().Be("fla-cor");
        e.Detalhes["selecoes"].Should().Be("fla-cor:1x2:casa=Won");
    }

    [Fact]
    public void Publica_bilhete_liquidado_com_o_saldo_atualizado_so_para_o_dono()
    {
        using var dono = _barramento.Assinar(_cliente.Value);
        using var outro = _barramento.Assinar(Guid.NewGuid());
        var id = Apostar(100m, "fla-cor:1x2:casa");

        Encerrar("fla-cor", 2, 1);

        dono.Leitor.TryRead(out var evento).Should().BeTrue();
        evento.Should().Be(new BilheteLiquidadoEvento(_cliente.Value, id, "Ganho", 185m, 585m));
        outro.Leitor.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public void Evento_SSE_do_bilhete_nao_leva_o_cliente()
    {
        var texto = StreamBilhetesTeste.Evento(new BilheteLiquidadoEvento(Guid.NewGuid(), Guid.Empty, "Ganho", 185m, 585.5m));

        texto.Should().StartWith("event: bilhete\ndata: {");
        texto.Should().Contain("\"status\":\"Ganho\"").And.Contain("\"valorPago\":185").And.Contain("\"saldo\":585.5");
        texto.Should().NotContain("cliente");
    }

    // ---------- manual com Void ----------

    [Fact]
    public void Liquidacao_manual_aceita_Void_e_devolve_o_stake()
    {
        var id = Apostar(100m, "fla-cor:1x2:casa");

        var r = _liquidacao.LiquidarBilhete(id,
            new Dictionary<SelectionId, SettlementResult> { [new SelectionId("fla-cor:1x2:casa")] = SettlementResult.Void }, _relogio.Agora);

        r.Status.Should().Be(StatusBilhete.Devolvido);
        r.PremioCreditado.Should().Be(100m);
        Saldo().Should().Be(500m);
        // O fim de jogo depois nao paga de novo.
        Encerrar("fla-cor", 2, 0);
        Saldo().Should().Be(500m);
    }

    // ---------- fechamento semanal ----------

    [Fact]
    public void Fechamento_conta_o_valor_pago_devolvido_zero_e_multipla_com_perna_anulada()
    {
        var consulta = new BilheteConsulta(_bancoBilhetes.Db);
        Apostar(100m, "fla-cor:1x2:casa");                          // ganha: +85
        Apostar(50m, "fla-cor:1x2:fora");                           // perde: -50
        Apostar(10m, "pal-sao:1x2:casa");                           // cancelado: 0
        Apostar(10m, "fla-cor:ambas_marcam:nao", "gre-int:1x2:casa"); // 1.85 x 1 = 18.50 -> +8.50

        Encerrar("fla-cor", 1, 0);
        Encerrar("pal-sao", 0, 0, StatusEncerramento.Cancelado);
        Encerrar("gre-int", 0, 0, StatusEncerramento.Abandonado);

        consulta.ResultadoLiquidado(_cliente, _relogio.Agora.AddDays(-1), _relogio.Agora.AddDays(1))
            .Should().Be(new Money(85m - 50m + 0m + 8.50m));
    }

    // ---------- integracao: aceite -> fim de jogo simulado -> carteira ----------

    [Fact]
    public async Task Ponta_a_ponta_aceite_encerrador_simulado_liquidacao_automatica_e_carteira()
    {
        // Servicos como no app: LiquidacaoAutomatica assina a FonteResultados; o encerrador do simulador
        // ao vivo publica nela.
        var fonte = new FonteResultados();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IFonteResultado>(fonte);
        services.AddSingleton<TimeProvider>(_relogio);
        services.AddScoped(_ => _bancoBilhetes.NovoContexto());
        services.AddScoped(_ => _bancoCarteira.NovoContexto());
        services.AddScoped<IWalletService>(sp => new WalletService(sp.GetRequiredService<CarteiraDbContext>()));
        services.AddSingleton<IRegistroAuditoria>(_auditoria);
        services.AddSingleton<TravaLiquidacao>();
        services.AddSingleton(_barramento);
        services.AddScoped<LiquidacaoService>();
        services.AddHostedService<LiquidacaoAutomatica>();
        await using var sp = services.BuildServiceProvider();
        var hosted = sp.GetServices<IHostedService>().Single();
        await hosted.StartAsync(default);

        using var push = _barramento.Assinar(_cliente.Value);
        var id = Apostar(100m, "fla-cor:1x2:empate"); // 3.40
        Saldo().Should().Be(400m);

        // Simulador: fla-cor vai ao vivo; o placar sai dos gols simulados; encerra depois da duracao.
        var opcoes = new SimuladorAoVivoOpcoes
        {
            Jogos = 1, MovimentoMinSegundos = 1000, MovimentoMaxSegundos = 1000,
            EventoMinSegundos = 1000, EventoMaxSegundos = 1000, DuracaoMinSegundos = 60, DuracaoMaxSegundos = 60,
        };
        var placares = new List<JogoEncerrado>();
        fonte.JogoEncerrado += placares.Add;
        var motor = new MotorAoVivo(_book, new Random(1), opcoes, fonte.Publicar);
        var inicio = _relogio.Agora;
        motor.Passo(inicio);
        motor.Passo(inicio.AddSeconds(60));

        var fim = placares.Should().ContainSingle().Subject;
        fim.Should().Be(new JogoEncerrado(new FixtureId("fla-cor"), 0, 0, StatusEncerramento.Encerrado, EncerradoEm: inicio.AddSeconds(60)));
        // Encerrado sai do book (payload nao cresce); o bilhete continua legivel pelos campos congelados.
        _book.Listar().Should().NotContain(j => j.Jogo.Id.Value == "fla-cor");

        // 0-0: "empate" ganha, 100 x 3.40. Espera o hosted service processar a fila.
        var evento = await push.Leitor.ReadAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        evento.Should().Be(new BilheteLiquidadoEvento(_cliente.Value, id, "Ganho", 340m, 740m));
        Bilhete(id).Status.Should().Be(StatusBilhete.Ganho);
        Bilhete(id).ValorPago.Should().Be(340m);
        Saldo().Should().Be(740m);
        _auditoria.Eventos.Should().ContainSingle(e => e.BilheteId == id && e.Ator == Ator.Sistema);

        await hosted.StopAsync(default);
    }
}

/// <summary>Acesso ao formato do evento SSE (internal no Orquestrador).</summary>
internal static class StreamBilhetesTeste
{
    public static string Evento(BilheteLiquidadoEvento e)
        => (string)typeof(BarramentoBilhetes).Assembly.GetType("DuplaChance.Orquestrador.StreamBilhetes")!
            .GetMethod("Evento", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [e])!;
}
