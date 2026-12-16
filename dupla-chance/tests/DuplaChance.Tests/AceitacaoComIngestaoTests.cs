using DuplaChance.Carteira;
using DuplaChance.Ingestao;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Aceitacao ponta a ponta pela porta REAL de ingestao (price book semeado pelo feed simulado),
// com carteira, risco e bilhetes reais sobre SQLite em memoria. Nenhum fake de odds aqui.
public sealed class AceitacaoComIngestaoTests : IAsyncLifetime, IDisposable
{
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    // Relogio do app no teste: comeca "agora" (jogos do feed simulado no futuro) e pode andar.
    private readonly RelogioFixo _relogio = new(DateTimeOffset.UtcNow);
    private readonly PriceBook _book;
    private readonly AjusteOddsFixo _ajuste = new();
    private readonly PriceBookOddsPort _odds;
    private readonly AtualizadorPrecos _atualizador;
    private readonly WalletService _carteira;
    private readonly BetAcceptanceService _aceitacao;
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public AceitacaoComIngestaoTests()
    {
        _book = new PriceBook(_relogio);
        _atualizador = new AtualizadorPrecos(new FeedSimulado(_relogio), _book, _relogio);
        _carteira = new WalletService(_bancoCarteira.Db);
        _odds = new PriceBookOddsPort(_book, _ajuste);
        _aceitacao = new BetAcceptanceService(
            _bancoBilhetes.Db,
            new ContaConsulta(_bancoCarteira.Db),
            _odds,
            new RiskEvaluator(Options.Create(new ParametrosRisco())),
            _carteira,
            _relogio);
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

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;

    private BetSlipInput Aposta(decimal valor, string requestId, params (string Jogo, string Mercado, string Selecao, decimal Odd)[] s)
        => new(
            _cliente,
            s.Length == 1 ? BetType.Simples : BetType.Multipla,
            s.Select(x => new BetSelectionInput(
                new FixtureId(x.Jogo), new MarketId(x.Mercado), new SelectionId(x.Selecao), x.Odd, 1)).ToList(),
            new Money(valor),
            requestId);

    [Fact]
    public void Aceita_aposta_simples_no_preco_da_casa()
    {
        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 1.85m)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(1.85m);
        r.RetornoPossivel.Should().Be(new Money(185m));
        Saldo().Should().Be(400m);
    }

    [Fact]
    public void Aceita_multipla_entre_jogos_com_o_produto_dos_precos_da_casa()
    {
        var r = _aceitacao.Apostar(Aposta(100m, "req-1",
            ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 1.85m),
            ("pal-sao", "pal-sao:ambas_marcam", "pal-sao:ambas_marcam:sim", 2.00m)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(3.70m);
        r.RetornoPossivel.Should().Be(new Money(370m));
    }

    [Fact]
    public void Recusa_com_odd_mudou_quando_o_cliente_manda_preco_diferente_do_semeado()
    {
        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 2.00m)));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be("odd mudou");
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Ids_de_jogo_e_mercado_divergentes_do_cliente_sao_trocados_pelos_reais()
    {
        // A selecao e do Fla x Cor; o cliente diz que ela e do Gre x Int.
        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("gre-int", "gre-int:1x2", "fla-cor:1x2:casa", 1.85m)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        var selecao = _bancoBilhetes.Db.Bilhetes.Include(b => b.Selecoes).Single().Selecoes.Single();
        selecao.FixtureId.Should().Be("fla-cor");
        selecao.MarketId.Should().Be("fla-cor:1x2");
    }

    [Fact]
    public void Multipla_com_duas_selecoes_do_mesmo_jogo_e_recusada()
    {
        // Os ids de jogo do pedido sao de jogos diferentes, mas as duas selecoes sao do Fla x Cor.
        var r = _aceitacao.Apostar(Aposta(100m, "req-1",
            ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 1.85m),
            ("pal-sao", "pal-sao:ambas_marcam", "fla-cor:ambas_marcam:sim", 1.90m)));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be(BetAcceptanceService.PrefixoMotivoMesmoJogo + ": Flamengo x Corinthians tem 2 seleções no bilhete. "
            + "Remova uma ou aposte em simples (combinar seleções do mesmo jogo será o Criar Aposta).");
        Saldo().Should().Be(500m);
        _bancoBilhetes.Db.Bilhetes.Should().BeEmpty();
    }

    [Fact]
    public void Recusa_selecao_que_nao_esta_no_book()
    {
        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:goleada", 9.00m)));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be("seleção indisponível");
        Saldo().Should().Be(500m);
    }

    // ---------- jogo que ja comecou (o feed ainda diz "agendado") ----------

    private DateTimeOffset InicioFlaCor() => _book.Listar().Single(j => j.Jogo.Id.Value == "fla-cor").Jogo.Inicio;

    [Fact]
    public void Aposta_em_jogo_com_inicio_no_passado_e_recusada()
    {
        // O relogio passa do inicio sem nenhuma atualizacao do feed: o jogo segue Scheduled no book.
        _relogio.Agora = InicioFlaCor().AddMinutes(1);
        _book.Listar().Single(j => j.Jogo.Id.Value == "fla-cor").Jogo.Status.Should().Be(FixtureStatus.Scheduled);

        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 1.85m)));

        r.Status.Should().Be(PlacementStatus.Recusada);
        r.Motivo.Should().Be("jogo já começou");
        Saldo().Should().Be(500m);
        _bancoBilhetes.Db.Bilhetes.Should().BeEmpty();
    }

    [Fact]
    public void No_horario_exato_do_inicio_ja_recusa()
    {
        _relogio.Agora = InicioFlaCor();

        _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 1.85m)))
            .Motivo.Should().Be("jogo já começou");
    }

    [Fact]
    public void Um_minuto_antes_do_inicio_aceita_normalmente()
    {
        _relogio.Agora = InicioFlaCor().AddMinutes(-1);

        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 1.85m)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        Saldo().Should().Be(400m);
    }

    [Fact]
    public void Ao_servir_os_mercados_de_jogo_ja_comecado_saem_fechados_e_os_futuros_abertos()
    {
        _relogio.Agora = InicioFlaCor().AddMinutes(1);

        var jogos = _book.Listar();

        jogos.Single(j => j.Jogo.Id.Value == "fla-cor").Mercados.Should().OnlyContain(m => !m.Aberto);
        jogos.Where(j => j.Jogo.Inicio > _relogio.Agora).Should().NotBeEmpty()
            .And.OnlyContain(j => j.Mercados.All(m => m.Aberto));
        // O preco segue no book, mas sai Suspended (o front desabilita a odd).
        _book.ObterPreco(new SelectionId("fla-cor:1x2:casa"))!.Estado.Should().Be(PriceState.Suspended);
        _book.MercadoAberto(new MarketId("fla-cor:1x2")).Should().BeFalse();
    }

    // ---------- fator global de odds (admin): display e aceite saem do mesmo ponto ----------

    /// <summary>Odd que o site mostra: o mesmo caminho de GET /api/ingestao/precos.</summary>
    private decimal OddServida(string selecao)
        => _book.Listar().SelectMany(j => j.Mercados).SelectMany(m => m.Selecoes)
            .Where(s => s.Selecao.Id.Value == selecao).Select(s => _odds.Ofertar(s.Preco)!.Odd).Single();

    [Fact]
    public void Com_fator_positivo_a_odd_servida_e_a_aceita_sao_a_mesma_e_a_base_vira_odd_mudou()
    {
        _ajuste.Fator = 10m;

        OddServida("fla-cor:1x2:casa").Should().Be(2.04m); // 1.85 x 1.10 = 2.035 -> 2.04

        _aceitacao.Apostar(Aposta(100m, "req-base", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 1.85m)))
            .Motivo.Should().Be("odd mudou");

        var r = _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", 2.04m)));
        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(2.04m);
        r.RetornoPossivel.Should().Be(new Money(204m));
        _bancoBilhetes.Db.Bilhetes.Include(b => b.Selecoes).Single().Selecoes.Single().Odd.Should().Be(2.04m);
    }

    [Fact]
    public void Com_fator_negativo_a_multipla_usa_o_produto_das_odds_ajustadas()
    {
        _ajuste.Fator = -10m;
        var casa = OddServida("fla-cor:1x2:casa");          // 1.85 x 0.90 = 1.665 -> 1.66 (par)
        var sim = OddServida("pal-sao:ambas_marcam:sim");  // 2.00 x 0.90 = 1.80
        casa.Should().Be(1.66m);
        sim.Should().Be(1.80m);

        var r = _aceitacao.Apostar(Aposta(100m, "req-1",
            ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", casa),
            ("pal-sao", "pal-sao:ambas_marcam", "pal-sao:ambas_marcam:sim", sim)));

        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(1.66m * 1.80m);
    }

    [Fact]
    public void Mudar_o_fator_depois_de_o_cliente_ver_a_odd_recusa_com_odd_mudou()
    {
        var vista = OddServida("fla-cor:1x2:casa");
        _ajuste.Fator = 5m;

        _aceitacao.Apostar(Aposta(100m, "req-1", ("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", vista)))
            .Motivo.Should().Be("odd mudou");
        Saldo().Should().Be(500m);
    }
}
