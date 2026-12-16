using DuplaChance.Carteira;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Semana 3: aceitacao de aposta. Carteira e bilhetes em SQLite em memoria; feed de odds falso com
// precos conhecidos; risco com os parametros padrao (odd maxima 20, valor maximo 2500, premio
// maximo 25000, descarrego acima de 80% de um limite).
public sealed class AceitacaoApostaTests : IDisposable
{
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly FeedFalso _feed = new();
    private readonly WalletService _carteira;
    private readonly BetAcceptanceService _servico;
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public AceitacaoApostaTests()
    {
        _carteira = new WalletService(_bancoCarteira.Db);
        _servico = new BetAcceptanceService(
            _bancoBilhetes.Db,
            new ContaConsulta(_bancoCarteira.Db),
            _feed,
            new RiskEvaluator(Options.Create(new ParametrosRisco())),
            _carteira,
            TimeProvider.System);
    }

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;
    private void Liberar(decimal valor) => _carteira.LiberarCredito(_cliente, new Money(valor), $"credito:{Guid.NewGuid()}");
    private List<Bilhete> Bilhetes() => _bancoBilhetes.Db.Bilhetes.Include(b => b.Selecoes).ToList();

    /// <summary>
    /// Pedido com as odds que o cliente diz ter visto, nas selecoes "sel-0", "sel-1"... dos mercados
    /// "mkt-0", "mkt-1"... Se o teste nao definiu o preco da selecao no feed, o feed fica com a
    /// mesma odd (o caso normal: o cliente viu o preco vigente).
    /// </summary>
    private BetSlipInput Pedido(BetType tipo, decimal valor, string requestId, params decimal[] oddsDoCliente)
    {
        for (var i = 0; i < oddsDoCliente.Length; i++)
            if (!_feed.Tem($"sel-{i}"))
                _feed.Definir($"sel-{i}", oddsDoCliente[i]);

        return new BetSlipInput(
            _cliente, tipo,
            oddsDoCliente.Select((odd, i) => new BetSelectionInput(
                new FixtureId($"jogo-{i}"), new MarketId($"mkt-{i}"), new SelectionId($"sel-{i}"), odd, 1)).ToList(),
            new Money(valor),
            requestId);
    }

    private void DeveRecusarSemReservar(PlacementResult r, string motivo, decimal saldoEsperado)
    {
        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Contain(motivo);
        r.BetId.Should().BeNull();
        Saldo().Should().Be(saldoEsperado);
        Bilhetes().Should().BeEmpty();
    }

    // ---------- aceitacao ----------

    [Fact]
    public void Aceita_aposta_simples_e_reserva_o_valor()
    {
        Liberar(500m);

        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.5m));

        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(2.5m);
        r.RetornoPossivel.Should().Be(new Money(250m));
        Saldo().Should().Be(400m);

        var bilhete = Bilhetes().Should().ContainSingle().Subject;
        bilhete.Id.Should().Be(r.BetId!.Value.Value);
        bilhete.Status.Should().Be(StatusBilhete.Aberto);
        bilhete.Valor.Should().Be(100m);
        bilhete.OddTotal.Should().Be(2.5m);
        bilhete.MesaDeRisco.Should().BeFalse();
        bilhete.Selecoes.Should().ContainSingle().Which.Odd.Should().Be(2.5m);
    }

    [Fact]
    public void Aceita_multipla_com_odd_igual_ao_produto_das_selecoes()
    {
        Liberar(500m);

        var r = _servico.Apostar(Pedido(BetType.Multipla, 100m, "req-1", 2.0m, 1.5m, 3.0m));

        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(9.0m);
        r.RetornoPossivel.Should().Be(new Money(900m));
        Saldo().Should().Be(400m);
        Bilhetes().Should().ContainSingle().Which.Selecoes.Should().HaveCount(3);
    }

    [Fact]
    public void Conta_pendente_pode_apostar()
    {
        Liberar(500m);
        var conta = new Conta(_cliente.Value, DateTimeOffset.UtcNow);
        conta.MarcarPendente();
        _bancoCarteira.Db.Contas.Add(conta);
        _bancoCarteira.Db.SaveChanges();

        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.0m));

        r.Status.Should().Be(PlacementStatus.Aceita);
    }

    [Fact]
    public void Descarregar_aceita_e_marca_o_bilhete_para_a_mesa_de_risco()
    {
        Liberar(5000m);

        // 2200 esta acima de 80% do valor maximo por aposta (2500), mas dentro do limite.
        var r = _servico.Apostar(Pedido(BetType.Simples, 2200m, "req-1", 2.0m));

        r.Status.Should().Be(PlacementStatus.EnviadaParaDescarrego);
        r.BetId.Should().NotBeNull();
        Saldo().Should().Be(2800m);

        var bilhete = Bilhetes().Should().ContainSingle().Subject;
        bilhete.MesaDeRisco.Should().BeTrue();
        bilhete.MotivoRisco.Should().NotBeNullOrEmpty();
        bilhete.Status.Should().Be(StatusBilhete.Aberto);
    }

    [Fact]
    public void Mesma_requisicao_duas_vezes_gera_um_bilhete_so_e_reserva_uma_vez()
    {
        Liberar(500m);
        var pedido = Pedido(BetType.Simples, 100m, "req-1", 2.0m);

        var primeira = _servico.Apostar(pedido);
        var segunda = _servico.Apostar(pedido);

        segunda.Should().Be(primeira);
        Saldo().Should().Be(400m);
        Bilhetes().Should().ContainSingle();
    }

    // ---------- precos da casa ----------

    [Fact]
    public void A_odd_gravada_no_bilhete_e_a_do_feed()
    {
        Liberar(500m);
        _feed.Definir("sel-0", 2.5m, versao: 7);

        // O cliente manda a versao 1; o bilhete guarda o preco e a versao que vieram do feed.
        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.5m));

        r.Status.Should().Be(PlacementStatus.Aceita);
        var selecao = Bilhetes().Should().ContainSingle().Subject.Selecoes.Should().ContainSingle().Subject;
        selecao.Odd.Should().Be(2.5m);
        selecao.VersaoVista.Should().Be(7);
    }

    [Fact]
    public void Odd_inflada_pelo_cliente_nao_vale_e_recusa_com_odd_mudou()
    {
        Liberar(500m);
        _feed.Definir("sel-0", 2.0m);

        // O feed diz 2.0; o cliente manda 19.0.
        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 19.0m));

        DeveRecusarSemReservar(r, "odd mudou", saldoEsperado: 500m);
    }

    [Fact]
    public void Odd_que_caiu_no_feed_recusa_com_odd_mudou()
    {
        Liberar(500m);
        _feed.Definir("sel-1", 1.4m);

        // Multipla: a segunda selecao caiu de 1.5 para 1.4 depois que o cliente viu.
        var r = _servico.Apostar(Pedido(BetType.Multipla, 100m, "req-1", 2.0m, 1.5m));

        DeveRecusarSemReservar(r, "odd mudou", saldoEsperado: 500m);
    }

    [Fact]
    public void Jogo_que_ja_comecou_recusa_mesmo_com_o_mercado_ainda_aberto_no_feed()
    {
        // O feed ainda diz "aberto" (nao atualizou entre os ciclos), mas o inicio ja passou: a
        // aceitacao recusa pelo relogio do app, sem depender do feed.
        Liberar(500m);
        _feed.Definir("sel-0", 2.0m, inicio: DateTimeOffset.UtcNow.AddMinutes(-1));

        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.0m));

        DeveRecusarSemReservar(r, "jogo já começou", saldoEsperado: 500m);
    }

    [Fact]
    public void Multipla_com_um_jogo_ja_comecado_e_recusada_inteira()
    {
        Liberar(500m);
        _feed.Definir("sel-0", 2.0m, inicio: DateTimeOffset.UtcNow.AddHours(2));
        _feed.Definir("sel-1", 1.5m, inicio: DateTimeOffset.UtcNow.AddSeconds(-5));

        var r = _servico.Apostar(Pedido(BetType.Multipla, 100m, "req-1", 2.0m, 1.5m));

        DeveRecusarSemReservar(r, "jogo já começou", saldoEsperado: 500m);
    }

    [Fact]
    public void Jogo_futuro_aceita_normalmente()
    {
        Liberar(500m);
        _feed.Definir("sel-0", 2.0m, inicio: DateTimeOffset.UtcNow.AddMinutes(5));

        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.0m));

        r.Status.Should().Be(PlacementStatus.Aceita);
        Saldo().Should().Be(400m);
    }

    [Fact]
    public void Mercado_fechado_recusa()
    {
        Liberar(500m);
        _feed.FecharMercado(FeedFalso.MercadoPadrao("sel-0"));

        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.0m));

        DeveRecusarSemReservar(r, "mercado fechado", saldoEsperado: 500m);
    }

    [Fact]
    public void Selecao_sem_preco_no_feed_recusa()
    {
        Liberar(500m);
        var pedido = Pedido(BetType.Simples, 100m, "req-1", 2.0m);
        _feed.Remover("sel-0");

        var r = _servico.Apostar(pedido);

        DeveRecusarSemReservar(r, "seleção indisponível", saldoEsperado: 500m);
    }

    [Fact]
    public void Selecao_com_preco_suspenso_recusa()
    {
        Liberar(500m);
        _feed.Definir("sel-0", 2.0m, PriceState.Suspended);

        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.0m));

        DeveRecusarSemReservar(r, "seleção indisponível", saldoEsperado: 500m);
    }

    // ---------- catalogo da casa: jogo e mercado vem do book, nao do cliente ----------

    [Fact]
    public void Bilhete_grava_o_jogo_e_o_mercado_reais_ignorando_os_ids_do_cliente()
    {
        Liberar(500m);
        _feed.Definir("sel-0", 2.0m, mercado: "fla-cor:1x2", jogo: "fla-cor");

        // O pedido diz jogo "jogo-0" e mercado "mkt-0"; a selecao e do Fla x Cor.
        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.0m));

        r.Status.Should().Be(PlacementStatus.Aceita);
        var selecao = Bilhetes().Single().Selecoes.Single();
        selecao.SelectionId.Should().Be("sel-0");
        selecao.MarketId.Should().Be("fla-cor:1x2");
        selecao.FixtureId.Should().Be("fla-cor");
    }

    [Fact]
    public void Mercado_aberto_informado_pelo_cliente_nao_libera_selecao_de_mercado_fechado()
    {
        Liberar(500m);
        _feed.Definir("sel-0", 2.0m, mercado: "fla-cor:1x2", jogo: "fla-cor");
        _feed.FecharMercado("fla-cor:1x2");

        // O cliente manda "mkt-0", que esta aberto; o mercado real da selecao esta fechado.
        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.0m));

        DeveRecusarSemReservar(r, "mercado fechado", saldoEsperado: 500m);
    }

    [Fact]
    public void Selecao_que_nao_existe_no_catalogo_recusa()
    {
        Liberar(500m);
        var pedido = Pedido(BetType.Simples, 100m, "req-1", 2.0m);
        _feed.Esquecer("sel-0");

        var r = _servico.Apostar(pedido);

        DeveRecusarSemReservar(r, "seleção indisponível", saldoEsperado: 500m);
    }

    [Fact]
    public void Multipla_com_duas_selecoes_do_mesmo_jogo_e_recusada()
    {
        Liberar(500m);
        _feed.Definir("sel-0", 1.85m, mercado: "fla-cor:1x2", jogo: "fla-cor");
        _feed.Definir("sel-1", 1.90m, mercado: "fla-cor:ambas_marcam", jogo: "fla-cor");

        var r = _servico.Apostar(Pedido(BetType.Multipla, 100m, "req-1", 1.85m, 1.90m));

        DeveRecusarSemReservar(r, $"{BetAcceptanceService.PrefixoMotivoMesmoJogo}: fla-cor tem 2 seleções", saldoEsperado: 500m);
    }

    [Fact]
    public void Multipla_com_a_mesma_selecao_repetida_e_recusada()
    {
        Liberar(500m);
        _feed.Definir("sel-0", 2.0m);
        var aposta = new BetSlipInput(
            _cliente, BetType.Multipla,
            new List<BetSelectionInput>
            {
                new(new FixtureId("jogo-0"), new MarketId("mkt-0"), new SelectionId("sel-0"), 2.0m, 1),
                new(new FixtureId("jogo-1"), new MarketId("mkt-1"), new SelectionId("sel-0"), 2.0m, 1),
            },
            new Money(100m), "req-1");

        var r = _servico.Apostar(aposta);

        DeveRecusarSemReservar(r, BetAcceptanceService.PrefixoMotivoMesmoJogo, saldoEsperado: 500m);
    }

    [Fact]
    public void Multipla_entre_jogos_diferentes_segue_aceita()
    {
        Liberar(500m);
        _feed.Definir("sel-0", 1.85m, mercado: "fla-cor:1x2", jogo: "fla-cor");
        _feed.Definir("sel-1", 2.00m, mercado: "pal-sao:ambas_marcam", jogo: "pal-sao");

        var r = _servico.Apostar(Pedido(BetType.Multipla, 100m, "req-1", 1.85m, 2.00m));

        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(3.70m);
        Bilhetes().Single().Selecoes.Select(s => s.FixtureId).Should().BeEquivalentTo("fla-cor", "pal-sao");
    }

    // ---------- recusas ----------

    [Fact]
    public void Recusa_conta_bloqueada()
    {
        Liberar(500m);
        var conta = new Conta(_cliente.Value, DateTimeOffset.UtcNow);
        conta.Bloquear();
        _bancoCarteira.Db.Contas.Add(conta);
        _bancoCarteira.Db.SaveChanges();

        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.0m));

        DeveRecusarSemReservar(r, "conta bloqueada", saldoEsperado: 500m);
    }

    [Fact]
    public void Recusa_por_credito_insuficiente_sem_reservar_nada()
    {
        Liberar(50m);

        var r = _servico.Apostar(Pedido(BetType.Simples, 100m, "req-1", 2.0m));

        DeveRecusarSemReservar(r, "crédito insuficiente", saldoEsperado: 50m);
    }

    [Fact]
    public void Valor_acima_do_limite_duro_recusa_em_vez_de_descarregar()
    {
        Liberar(5000m);

        // 3000 passa do valor maximo por aposta (2500).
        var r = _servico.Apostar(Pedido(BetType.Simples, 3000m, "req-1", 2.0m));

        DeveRecusarSemReservar(r, "acima do máximo por aposta", saldoEsperado: 5000m);
    }

    [Fact]
    public void Premio_acima_do_limite_duro_recusa_em_vez_de_descarregar()
    {
        Liberar(5000m);

        // 2400 x (5 x 5 = 25) = 60000, acima do teto de pagamento por bilhete (50000, fonte unica do limite).
        var r = _servico.Apostar(Pedido(BetType.Multipla, 2400m, "req-1", 5.0m, 5.0m));

        DeveRecusarSemReservar(r, "acima do teto de pagamento", saldoEsperado: 5000m);
    }

    [Fact]
    public void Recusa_selecao_acima_da_odd_maxima_por_selecao_e_combinada_acima_do_teto()
    {
        Liberar(500m);

        // Uma selecao de 501: acima da odd maxima por selecao (500), mesmo numa multipla de odd total aceitavel (751,5).
        var r = _servico.Apostar(Pedido(BetType.Multipla, 1m, "req-1", 501.0m, 1.5m));
        DeveRecusarSemReservar(r, "máxima por seleção", saldoEsperado: 500m);

        _feed.Definir("sel-0", 5.0m);
        _feed.Definir("sel-1", 5.0m);
        // 5 x 5 = 25: antes barrada (odd total > 20), agora aceita (cada selecao <= 500, combinada <= 1000).
        _servico.Apostar(Pedido(BetType.Multipla, 10m, "req-2", 5.0m, 5.0m)).Status.Should().Be(PlacementStatus.Aceita);
    }
}
