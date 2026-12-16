using DuplaChance.Carteira;
using DuplaChance.Ingestao;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// D2: prob. justa no aceite e no fechamento por selecao; relatorio de hold teorico x GGR real e CLV.
public sealed class ClvTests : IDisposable
{
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly RelogioFixo _relogio = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    private readonly PriceBook _book;
    private readonly WalletService _carteira;
    private readonly ClientId _cliente = new(Guid.NewGuid());
    private readonly DateTimeOffset _inicio;

    public ClvTests()
    {
        _inicio = _relogio.Agora.AddHours(3);
        _book = new PriceBook(_relogio);
        _book.Atualizar(Lote(2.00m, 0.48m, 1), _relogio.Agora);
        _carteira = new WalletService(_bancoCarteira.Db);
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
    }

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    // 1x2 de um jogo: casa com a odd/prob dadas; empate/fora fixos.
    private LoteOdds Lote(decimal oddCasa, decimal probCasa, long versao, bool aoVivo = false)
    {
        var jogo = new FixtureId("j1");
        var mid = new MarketId("j1:1x2");
        Price P(string op, decimal odd, decimal p) => new(new SelectionId($"j1:1x2:{op}"), odd, PriceState.Open, versao, _relogio.Agora, p);
        return new LoteOdds(
            [new Fixture(jogo, "x", "A", "B", _inicio, FixtureStatus.Scheduled, Liga: "Liga X")],
            [new Market(mid, jogo, "1x2", "Resultado final", PriceState.Open, AoVivo: aoVivo)],
            [new Selection(new SelectionId("j1:1x2:casa"), mid, "A"), new Selection(new SelectionId("j1:1x2:empate"), mid, "Empate"),
             new Selection(new SelectionId("j1:1x2:fora"), mid, "B")],
            [P("casa", oddCasa, probCasa), P("empate", 3.40m, 0.27m), P("fora", 3.60m, 0.25m)]);
    }

    private PlacementResult Apostar(decimal valor, decimal odd) => new BetAcceptanceService(
            _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), new PriceBookOddsPort(_book, new AjusteOddsFixo()),
            new RiskEvaluator(Options.Create(new ParametrosRisco())), _carteira, _relogio)
        .Apostar(new BetSlipInput(_cliente, BetType.Simples,
            [new BetSelectionInput(new FixtureId("j1"), new MarketId("j1:1x2"), new SelectionId("j1:1x2:casa"), odd, 1)],
            new Money(valor), $"req-{Guid.NewGuid():N}"));

    [Fact]
    public void Grava_a_prob_justa_no_aceite_e_o_fechamento_na_liquidacao_e_o_relatorio_agrega()
    {
        Apostar(100m, 2.00m).Status.Should().Be(PlacementStatus.Aceita);

        // O mercado anda antes do inicio (fechamento = ultimo pre-jogo): casa 0.48 -> 0.55.
        _relogio.Agora = _inicio.AddMinutes(-5);
        _book.Atualizar(Lote(1.75m, 0.55m, 2), _relogio.Agora);
        // Depois do inicio, preco ao vivo NAO muda o fechamento.
        _relogio.Agora = _inicio.AddMinutes(10);
        _book.Atualizar(Lote(1.20m, 0.80m, 3, aoVivo: true), _relogio.Agora);
        _book.ProbabilidadeJustaDeFechamento(new SelectionId("j1:1x2:casa")).Should().Be(0.55m);

        new LiquidacaoService(_bancoBilhetes.NovoContexto(), new WalletService(_bancoCarteira.NovoContexto()),
                fechamento: new FechamentoPriceBook(_book))
            .LiquidarJogo(new JogoEncerrado(new FixtureId("j1"), 2, 0, StatusEncerramento.Encerrado), _inicio.AddHours(2));

        var sel = _bancoBilhetes.NovoContexto().Bilhetes.Include(b => b.Selecoes).Single().Selecoes.Single();
        sel.ProbJustaAceite.Should().Be(0.48m);
        sel.ProbJustaFechamento.Should().Be(0.55m);

        var r = new RelatorioPrecificacao(_bancoBilhetes.NovoContexto()).Gerar(_relogio.Agora.AddDays(-1), _relogio.Agora.AddDays(1));
        var m = r.PorMercado.Single();
        m.Grupo.Should().Be("1x2");
        m.HoldTeorico.Should().Be(1m - 2.00m * 0.48m);          // 4%: a margem embutida no preco aceito
        (m.Apostado, m.Pago, m.Ggr).Should().Be((100m, 200m, -100m));
        m.HoldReal.Should().Be(-1m);
        m.ClvMedio.Should().Be(2.00m * 0.55m - 1m);              // +10%: o apostador bateu o fechamento
        m.VariacaoProbMedia.Should().Be(0.07m);
        r.PorLiga.Single().Grupo.Should().Be("Liga X");
        r.Total.Selecoes.Should().Be(1);
    }

    [Fact]
    public void Sem_prob_justa_no_preco_nada_e_gravado_e_o_relatorio_nao_inventa()
    {
        var semProb = Lote(2.00m, 0.48m, 5);
        _book.Atualizar(semProb with { Precos = semProb.Precos.Select(p => p with { ProbabilidadeJusta = null }).ToList() }, _relogio.Agora);
        Apostar(50m, 2.00m).Status.Should().Be(PlacementStatus.Aceita);
        var sel = _bancoBilhetes.NovoContexto().Bilhetes.Include(b => b.Selecoes).Single().Selecoes.Single();
        sel.ProbJustaAceite.Should().BeNull();
        var r = new RelatorioPrecificacao(_bancoBilhetes.NovoContexto()).Gerar(_relogio.Agora.AddDays(-1), _relogio.Agora.AddDays(1));
        r.Total.HoldTeorico.Should().BeNull();
        r.Total.ClvMedio.Should().BeNull();
    }

    // ---------- CLV duravel (fechamento_clv) ----------

    // Job de captura com o banco dos testes e a porta de um PriceBook (outro book = outro processo).
    private CapturaFechamentoClv Captura(PriceBook book)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _bancoBilhetes.NovoContexto());
        services.AddSingleton<ICapturaFechamentoPort>(new FechamentoPriceBook(book));
        return new CapturaFechamentoClv(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _relogio,
            NullLogger<CapturaFechamentoClv>.Instance);
    }

    private List<FechamentoClv> Persistidos() => _bancoBilhetes.NovoContexto().FechamentosClv.OrderBy(f => f.SelectionId).ToList();

    [Fact]
    public void Reinicio_entre_o_aceite_e_a_liquidacao_preserva_o_clv()
    {
        Apostar(100m, 2.00m).Status.Should().Be(PlacementStatus.Aceita);
        _relogio.Agora = _inicio.AddMinutes(-5);
        _book.Atualizar(Lote(1.75m, 0.55m, 2), _relogio.Agora);

        // Pre-jogo ainda aberto: nada e gravado (o fechamento ainda pode mudar).
        Captura(_book).Passo().Should().Be(0);

        // Virada pre-jogo -> ao vivo: o job grava a linha de fechamento das 3 selecoes.
        _relogio.Agora = _inicio.AddSeconds(30);
        Captura(_book).Passo().Should().Be(3);
        var casa = Persistidos().Single(f => f.SelectionId == "j1:1x2:casa");
        (casa.ProbJusta, casa.FixtureId, casa.MarketId, casa.InicioJogo).Should().Be((0.55m, "j1", "j1:1x2", _inicio));

        // REINICIO no meio do jogo: o book novo nao tem fechamento (o jogo ja comecou quando o feed voltou).
        var bookNovo = new PriceBook(_relogio);
        _relogio.Agora = _inicio.AddMinutes(20);
        bookNovo.Atualizar(Lote(1.30m, 0.75m, 4, aoVivo: true), _relogio.Agora);
        bookNovo.ProbabilidadeJustaDeFechamento(new SelectionId("j1:1x2:casa")).Should().BeNull();

        new LiquidacaoService(_bancoBilhetes.NovoContexto(), new WalletService(_bancoCarteira.NovoContexto()),
                fechamento: new FechamentoPriceBook(bookNovo))
            .LiquidarJogo(new JogoEncerrado(new FixtureId("j1"), 2, 0, StatusEncerramento.Encerrado), _inicio.AddHours(2));

        var sel = _bancoBilhetes.NovoContexto().Bilhetes.Include(b => b.Selecoes).Single().Selecoes.Single();
        sel.ProbJustaFechamento.Should().Be(0.55m, "veio do banco, nao do book em memoria");

        var r = new RelatorioPrecificacao(_bancoBilhetes.NovoContexto()).Gerar(_inicio.AddDays(-1), _inicio.AddDays(1));
        r.Total.ComClv.Should().Be(1);
        r.Total.Selecoes.Should().Be(1);
        r.Total.ClvMedio.Should().Be(2.00m * 0.55m - 1m);
    }

    [Fact]
    public void O_fechamento_e_capturado_uma_vez_e_nao_e_sobrescrito_ao_vivo()
    {
        _relogio.Agora = _inicio.AddMinutes(-1);
        _book.Atualizar(Lote(1.90m, 0.50m, 2), _relogio.Agora);
        _relogio.Agora = _inicio.AddSeconds(10);
        var job = Captura(_book);
        job.Passo().Should().Be(3);

        // Ticks ao vivo: nem o book nem o banco mudam.
        for (var v = 3; v < 6; v++)
        {
            _relogio.Agora = _inicio.AddMinutes(v * 5);
            _book.Atualizar(Lote(1.10m + v / 10m, 0.80m, v, aoVivo: true), _relogio.Agora);
            job.Passo().Should().Be(0);
        }
        _book.ProbabilidadeJustaDeFechamento(new SelectionId("j1:1x2:casa")).Should().Be(0.50m);

        // Mesmo se o book em memoria mudar depois da captura (ex.: o feed adiou o inicio e voltou a cotar pre-jogo),
        // e mesmo num processo novo (job novo, sem memoria do que ja capturou), a linha gravada nao e sobrescrita.
        var adiado = Lote(2.40m, 0.40m, 9) with { Jogos = [new Fixture(new FixtureId("j1"), "x", "A", "B", _inicio.AddHours(1), FixtureStatus.Scheduled, Liga: "Liga X")] };
        _book.Atualizar(adiado, _relogio.Agora);
        _relogio.Agora = _inicio.AddHours(2);
        _book.ProbabilidadeJustaDeFechamento(new SelectionId("j1:1x2:casa")).Should().Be(0.40m);
        Captura(_book).Passo().Should().Be(0);
        Persistidos().Should().HaveCount(3);
        Persistidos().Single(f => f.SelectionId == "j1:1x2:casa").ProbJusta.Should().Be(0.50m);
    }

    [Fact]
    public void Relatorio_conta_o_fechamento_persistido_mesmo_sem_ele_gravado_no_bilhete()
    {
        Apostar(100m, 2.00m).Status.Should().Be(PlacementStatus.Aceita);
        _relogio.Agora = _inicio.AddMinutes(1);
        Captura(_book).Passo().Should().Be(3);

        // Bilhete ainda aberto (jogo em andamento): sem ProbJustaFechamento na selecao, mas o relatorio ja tem o CLV.
        var sel = _bancoBilhetes.NovoContexto().Bilhetes.Include(b => b.Selecoes).Single().Selecoes.Single();
        sel.ProbJustaFechamento.Should().BeNull();
        var r = new RelatorioPrecificacao(_bancoBilhetes.NovoContexto()).Gerar(_inicio.AddDays(-1), _inicio.AddDays(1));
        (r.Total.Selecoes, r.Total.ComClv).Should().Be((1, 1));
        r.Total.ClvMedio.Should().Be(2.00m * 0.48m - 1m);
    }
}
