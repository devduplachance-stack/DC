using DuplaChance.Carteira;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Integracao do carry-forward: tudo real (aceitacao, liquidacao, BilheteConsulta, fechamento),
// sobre os dois bancos SQLite em memoria. So o feed de odds e o relogio sao falsos.
public sealed class FechamentoIntegracaoTests : IDisposable
{
    // Corte: domingo, 23:59, horario de Brasilia.
    private static readonly DateTimeOffset Corte = new(2026, 11, 15, 23, 59, 0, TimeSpan.FromHours(-3));
    private static readonly DateTimeOffset Inicio = Corte.AddDays(-7);

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly FeedFalso _feed = new();
    private readonly RelogioFixo _relogio = new(Corte.AddDays(-2)); // sexta-feira
    private readonly WalletService _carteira;
    private readonly BetAcceptanceService _aceitacao;
    private readonly LiquidacaoService _liquidacao;
    private readonly FechamentoService _fechamento;
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public FechamentoIntegracaoTests()
    {
        _carteira = new WalletService(_bancoCarteira.Db, _relogio);
        _aceitacao = new BetAcceptanceService(
            _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), _feed,
            new RiskEvaluator(Options.Create(new ParametrosRisco())), _carteira, _relogio);
        _liquidacao = new LiquidacaoService(_bancoBilhetes.Db, _carteira);
        _fechamento = new FechamentoService(_bancoCarteira.Db, new BilheteConsulta(_bancoBilhetes.Db));
    }

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;

    private Guid ApostarSimples(string selecao, decimal odd, decimal valor)
    {
        _feed.Definir(selecao, odd);
        var r = _aceitacao.Apostar(new BetSlipInput(
            _cliente, BetType.Simples,
            new List<BetSelectionInput>
            {
                new(new FixtureId($"jogo-{selecao}"), new MarketId($"mkt-{selecao}"), new SelectionId(selecao), odd, 1),
            },
            new Money(valor),
            $"req-{selecao}"));
        r.Status.Should().Be(PlacementStatus.Aceita);
        return r.BetId!.Value.Value;
    }

    /// <summary>Liquida o bilhete no instante dado (o relogio da carteira anda junto).</summary>
    private void Liquidar(Guid bilhete, string selecao, SettlementResult resultado, DateTimeOffset quando)
    {
        _relogio.Agora = quando;
        _liquidacao.LiquidarBilhete(
            bilhete, new Dictionary<SelectionId, SettlementResult> { [new SelectionId(selecao)] = resultado }, quando);
    }

    [Fact]
    public void Bilhete_aberto_atravessa_o_corte_e_entra_na_semana_em_que_e_liquidado()
    {
        // Semana 1: libera 500 e faz duas apostas de 100.
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
        var bilheteA = ApostarSimples("sel-a", 2.0m, 100m);
        var bilheteB = ApostarSimples("sel-b", 3.0m, 100m);

        // Sabado: A ganha (premio 200). B segue aberto.
        Liquidar(bilheteA, "sel-a", SettlementResult.Won, Corte.AddDays(-1));
        Saldo().Should().Be(500m); // 500 - 100 - 100 + 200

        var semana1 = _fechamento.FecharSemana(_cliente, Inicio, Corte);

        semana1.ResultadoSemana.Should().Be(100m);  // so o bilhete A: 200 - 100
        semana1.SomaAbertos.Should().Be(100m);      // stake do bilhete B
        semana1.APagar.Should().Be(100m);
        semana1.PendenciaCriada.Should().BeNull();
        semana1.NovoEstado.Should().Be(EstadoConta.Ativa);
        Saldo().Should().Be(-100m);                 // carrega a reserva do bilhete B

        // Semana 2: B ganha na terca (premio 300). O resultado dele entra nesta semana.
        Liquidar(bilheteB, "sel-b", SettlementResult.Won, Corte.AddDays(2));
        Saldo().Should().Be(200m);

        var semana2 = _fechamento.FecharSemana(_cliente, Corte, Corte.AddDays(7));

        semana2.ResultadoSemana.Should().Be(200m);  // bilhete B: 300 - 100
        semana2.SomaAbertos.Should().Be(0m);
        semana2.APagar.Should().Be(200m);
        Saldo().Should().Be(0m);
    }

    [Fact]
    public void Fechamento_atrasado_da_o_mesmo_resultado_que_o_fechamento_na_hora()
    {
        // Semana 1, igual ao teste acima: A ganha no sabado, B fica aberto no corte.
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
        var bilheteA = ApostarSimples("sel-a", 2.0m, 100m);
        var bilheteB = ApostarSimples("sel-b", 3.0m, 100m);
        Liquidar(bilheteA, "sel-a", SettlementResult.Won, Corte.AddDays(-1));

        // O fechamento de domingo NAO rodou. Na segunda e na terca a semana nova ja anda:
        // credito novo, aposta nova, e o bilhete B (que estava aberto no corte) ganha.
        _relogio.Agora = Corte.AddDays(1);
        _carteira.LiberarCredito(_cliente, new Money(300m), "credito:2");
        ApostarSimples("sel-c", 2.0m, 50m);
        Liquidar(bilheteB, "sel-b", SettlementResult.Won, Corte.AddDays(2));
        Saldo().Should().Be(500m + 300m - 50m + 300m);

        // Quarta-feira: roda o fechamento do domingo.
        var semana1 = _fechamento.FecharSemana(_cliente, Inicio, Corte);

        semana1.ResultadoSemana.Should().Be(100m);  // so o bilhete A
        semana1.SomaAbertos.Should().Be(100m);      // B estava aberto no corte; C nem existia
        semana1.APagar.Should().Be(100m);
        semana1.SaldoAposCorte.Should().Be(-100m);

        // Saldo de agora = saldo do corte (-100) + o que aconteceu na semana nova.
        Saldo().Should().Be(-100m + 300m - 50m + 300m);

        // E a semana 2 enxerga o bilhete B, liquidado nela.
        var consulta = new BilheteConsulta(_bancoBilhetes.Db);
        consulta.ResultadoLiquidado(_cliente, Corte, Corte.AddDays(7)).Amount.Should().Be(200m);
        consulta.SomaStakesAbertos(_cliente, Corte.AddDays(7)).Amount.Should().Be(50m);
    }

    [Fact]
    public void Liquidacao_retroativa_carimba_o_premio_na_semana_do_bilhete()
    {
        // Semana 1: libera 500 e aposta 100 no bilhete A (odd 2.5) na sexta.
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
        var bilhete = ApostarSimples("sel-a", 2.5m, 100m);

        // Terca da semana seguinte: o resultado de sabado so chega agora e e liquidado com o
        // instante real do jogo (retroativo, antes do corte). O relogio da carteira marca terca.
        var sabado = Corte.AddDays(-1);
        _relogio.Agora = Corte.AddDays(2);
        _liquidacao.LiquidarBilhete(
            bilhete, new Dictionary<SelectionId, SettlementResult> { [new SelectionId("sel-a")] = SettlementResult.Won },
            sabado);

        // Premio e bilhete com o mesmo carimbo: o sabado, nao a terca.
        var premio = _bancoCarteira.Db.Lancamentos.Single(x => x.Tipo == LedgerType.Premio);
        premio.CriadoEm.Should().Be(sabado);
        premio.Valor.Should().Be(250m);
        _bancoBilhetes.Db.Bilhetes.Single(b => b.Id == bilhete).LiquidadoEm.Should().Be(sabado);

        // O fechamento do domingo, rodado depois, conta o premio na semana certa.
        var semana1 = _fechamento.FecharSemana(_cliente, Inicio, Corte);

        semana1.ResultadoSemana.Should().Be(150m);  // 250 - 100
        semana1.SomaAbertos.Should().Be(0m);
        semana1.APagar.Should().Be(150m);
        semana1.SaldoAposCorte.Should().Be(0m);
        Saldo().Should().Be(0m);                    // o premio foi zerado junto com a semana dele

        // E a semana 2 nao ve nada desse bilhete.
        var semana2 = _fechamento.FecharSemana(_cliente, Corte, Corte.AddDays(7));
        semana2.ResultadoSemana.Should().Be(0m);
        semana2.APagar.Should().Be(0m);
        Saldo().Should().Be(0m);
    }

    [Fact]
    public void Bilhete_liquidado_depois_do_corte_ainda_conta_como_aberto_naquele_corte()
    {
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
        var bilhete = ApostarSimples("sel-a", 2.0m, 100m);

        // O bilhete perde na segunda-feira, depois do corte, e o fechamento do domingo roda atrasado.
        Liquidar(bilhete, "sel-a", SettlementResult.Lost, Corte.AddDays(1));

        var consulta = new BilheteConsulta(_bancoBilhetes.Db);
        consulta.SomaStakesAbertos(_cliente, Corte).Amount.Should().Be(100m);
        consulta.ResultadoLiquidado(_cliente, Inicio, Corte).Amount.Should().Be(0m);
        consulta.ResultadoLiquidado(_cliente, Corte, Corte.AddDays(7)).Amount.Should().Be(-100m);
    }

    // ---------- direcao do dinheiro: resultado da casa (GGR) = stake - retorno ----------
    // resultadoSemana e do CLIENTE (retorno - stake). O da casa e sempre o oposto: negativo na semana em
    // que o cliente ganha. Estes testes travam o sinal.

    private (decimal Cliente, decimal CasaBilhete, decimal CasaConsulta, FechamentoResultado Fechamento) Semana(
        decimal odd, SettlementResult resultado)
    {
        _carteira.LiberarCredito(_cliente, new Money(100m), "credito:ggr");
        var id = ApostarSimples("sel-ggr", odd, 100m);
        Liquidar(id, "sel-ggr", resultado, Corte.AddDays(-1));
        var consulta = new BilheteConsulta(_bancoBilhetes.Db);
        var bilhete = _bancoBilhetes.Db.Bilhetes.Single(b => b.Id == id);
        return (consulta.ResultadoLiquidado(_cliente, Inicio, Corte).Amount,
            bilhete.ResultadoCasa!.Value,
            consulta.ResultadoCasa(Inicio, Corte).Amount, // todos os clientes (so este aqui)
            _fechamento.FecharSemana(_cliente, Inicio, Corte));
    }

    [Fact]
    public void Cliente_ganha_24_50_entao_a_casa_fica_negativa_em_24_50()
    {
        // Linha de quarto meio ganha: 100 x (1.49 + 1) / 2 = 124,50 creditados.
        var r = Semana(1.49m, SettlementResult.HalfWon);

        r.Cliente.Should().Be(24.50m);
        r.CasaBilhete.Should().Be(-24.50m);
        r.CasaConsulta.Should().Be(-24.50m);
        r.Fechamento.ResultadoSemana.Should().Be(24.50m);   // do cliente
        r.Fechamento.ResultadoCasa.Should().Be(-24.50m);    // da casa: negativa
        r.Fechamento.APagar.Should().Be(24.50m);            // a casa paga
        r.Fechamento.PendenciaCriada.Should().BeNull();
    }

    [Fact]
    public void Void_a_casa_fica_em_zero()
    {
        var r = Semana(2.00m, SettlementResult.Void);

        r.Cliente.Should().Be(0m);
        r.CasaBilhete.Should().Be(0m);
        r.CasaConsulta.Should().Be(0m);
        r.Fechamento.ResultadoSemana.Should().Be(0m);
        r.Fechamento.ResultadoCasa.Should().Be(0m);
        r.Fechamento.APagar.Should().Be(0m);
        r.Fechamento.PendenciaCriada.Should().BeNull();
    }

    [Fact]
    public void Cliente_perde_100_entao_a_casa_fica_positiva_em_100()
    {
        var r = Semana(2.00m, SettlementResult.Lost);

        r.Cliente.Should().Be(-100m);
        r.CasaBilhete.Should().Be(100m);
        r.CasaConsulta.Should().Be(100m);
        r.Fechamento.ResultadoSemana.Should().Be(-100m);
        r.Fechamento.ResultadoCasa.Should().Be(100m);       // da casa: positiva
        r.Fechamento.APagar.Should().Be(0m);
        r.Fechamento.PendenciaCriada!.Valor.Should().Be(100m); // o cliente deve
    }

    [Fact]
    public void Resultado_da_casa_soma_varios_clientes_e_e_o_oposto_da_soma_dos_clientes()
    {
        var outro = new ClientId(Guid.NewGuid());
        _carteira.LiberarCredito(_cliente, new Money(100m), "credito:a");
        _carteira.LiberarCredito(outro, new Money(50m), "credito:b");
        var ganha = ApostarSimples("sel-ganha", 3.00m, 100m);          // cliente +200
        _feed.Definir("sel-perde", 2.00m);
        var perde = _aceitacao.Apostar(new BetSlipInput(outro, BetType.Simples,
            [new(new FixtureId("jogo-sel-perde"), new MarketId("mkt-sel-perde"), new SelectionId("sel-perde"), 2.00m, 1)],
            new Money(50m), "req-outro")).BetId!.Value.Value;          // outro -50
        Liquidar(ganha, "sel-ganha", SettlementResult.Won, Corte.AddDays(-1));
        Liquidar(perde, "sel-perde", SettlementResult.Lost, Corte.AddDays(-1));
        var consulta = new BilheteConsulta(_bancoBilhetes.Db);

        consulta.ResultadoCasa(Inicio, Corte).Amount.Should().Be(-150m); // -200 + 50
        consulta.ResultadoCasa(Inicio, Corte, _cliente).Amount.Should().Be(-200m);
        consulta.ResultadoCasa(Inicio, Corte, outro).Amount.Should().Be(50m);
        (consulta.ResultadoLiquidado(_cliente, Inicio, Corte).Amount + consulta.ResultadoLiquidado(outro, Inicio, Corte).Amount)
            .Should().Be(150m);
    }

    [Fact]
    public void Empate_apurado_e_ganho_no_selo_mas_zero_no_fechamento_e_no_ggr()
    {
        // Multipla 100: perna ganha a 2.00 x meia-derrota (x0.5) = 100 de volta. O status e so o selo.
        _carteira.LiberarCredito(_cliente, new Money(100m), "credito:empate");
        _feed.Definir("sel-g", 2.00m);
        _feed.Definir("sel-q", 1.90m);
        var id = _aceitacao.Apostar(new BetSlipInput(_cliente, BetType.Multipla,
            [
                new(new FixtureId("jogo-g"), new MarketId("mkt-g"), new SelectionId("sel-g"), 2.00m, 1),
                new(new FixtureId("jogo-q"), new MarketId("mkt-q"), new SelectionId("sel-q"), 1.90m, 1),
            ],
            new Money(100m), "req-empate")).BetId!.Value.Value;
        _relogio.Agora = Corte.AddDays(-1);
        _liquidacao.LiquidarBilhete(id, new Dictionary<SelectionId, SettlementResult>
        {
            [new SelectionId("sel-g")] = SettlementResult.Won,
            [new SelectionId("sel-q")] = SettlementResult.HalfLost,
        }, Corte.AddDays(-1));

        var b = _bancoBilhetes.Db.Bilhetes.Single(x => x.Id == id);
        b.Status.Should().Be(StatusBilhete.Ganho);
        b.ValorPago.Should().Be(100m);
        b.ResultadoCasa.Should().Be(0m);
        new BilheteConsulta(_bancoBilhetes.Db).ResultadoCasa(Inicio, Corte).Amount.Should().Be(0m);
        var f = _fechamento.FecharSemana(_cliente, Inicio, Corte);
        f.ResultadoSemana.Should().Be(0m);
        f.ResultadoCasa.Should().Be(0m);
        f.APagar.Should().Be(0m);
        f.PendenciaCriada.Should().BeNull();
    }
}
