using DuplaChance.Carteira;
using DuplaChance.Orquestrador;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Cashout: valor pela formula, indisponibilidade, execucao (credita uma vez), "valor mudou" e a corrida com a liquidacao.
public sealed class CashoutTests : IDisposable
{
    private const decimal Margem = 0.06m;
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly FeedFalso _feed = new();
    private readonly CriarApostaFalso _criarAposta = new();
    private readonly TravaLiquidacao _trava = new();
    private readonly WalletService _carteira;
    private readonly CashoutService _cashout;
    private readonly Guid _cliente = Guid.NewGuid();

    public CashoutTests()
    {
        _carteira = new WalletService(_bancoCarteira.Db);
        _cashout = Servico(_bancoBilhetes.Db, _carteira, _feed, _criarAposta, _trava);
    }

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    private static CashoutService Servico(OrquestradorDbContext db, IWalletService carteira, IOddsIngestionPort odds, ICriarApostaPort? criar, TravaLiquidacao trava)
        => new(db, odds, carteira, new RelogioFixo(T0), trava, Options.Create(new CashoutOpcoes { Margem = Margem }), criar,
            espera: new EsperaAceiteAoVivo(), aceite: Options.Create(new AceiteOpcoes { AtrasoAceiteAoVivoSegundos = 0 }));

    private sealed class CriarApostaFalso : ICriarApostaPort
    {
        public decimal? Probabilidade { get; set; } = 0.2m;
        public ResultadoCriarAposta Cotar(IReadOnlyList<SelectionId> pernas) => Probabilidade is { } p
            ? new ResultadoCriarAposta(new CotacaoCriarAposta(new FixtureId("j"), 4m, 4m, p, 0.05m, new ParametrosModeloGols(1.4, 1.1, -0.05),
                [], null, null, null, T0.AddDays(1)), null)
            : new ResultadoCriarAposta(null, "Criar Aposta: só pré-jogo por enquanto (o jogo já começou)");
    }

    /// <summary>Bilhete aberto com as pernas (selecao, odd tomada); o feed fica com a odd/prob. justa atual dada.</summary>
    private Bilhete Bilhete(BetType tipo, decimal stake, params (string Sel, decimal OddTomada)[] pernas)
    {
        var odd = pernas.Aggregate(1m, (a, p) => a * p.OddTomada);
        var b = new Bilhete(Guid.NewGuid(), _cliente, Guid.NewGuid().ToString("N"), tipo, stake, odd, Math.Round(stake * odd, 2), false, null, T0,
            pernas.Select(p => new BilheteSelecao($"jogo-{p.Sel}", $"mkt-{p.Sel}", p.Sel, p.OddTomada, 1)));
        _bancoBilhetes.Db.Bilhetes.Add(b);
        _bancoBilhetes.Db.SaveChanges();
        return b;
    }

    private void Apurar(Bilhete b, string sel, ResultadoSelecao r)
    {
        b.Selecoes.Single(s => s.SelectionId == sel).Apurar(r, null);
        _bancoBilhetes.Db.SaveChanges();
    }

    private static decimal Esperado(decimal bruto) => Math.Floor(bruto * (1m - Margem) * 100m) / 100m;

    // ---------- valor ----------

    [Fact]
    public void Simples_vale_stake_x_odd_tomada_x_prob_justa_atual_menos_a_margem()
    {
        var b = Bilhete(BetType.Simples, 100m, ("a", 2.0m));
        _feed.Definir("a", 1.8m, probJusta: 0.52m); // a odd mexeu: vale a prob. justa ATUAL

        var c = _cashout.Cotar(b.Id, _cliente)!;

        c.Disponivel.Should().BeTrue();
        c.Valor.Should().Be(Esperado(100m * 2.0m * 0.52m)).And.Be(97.76m);
        c.Versao.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Multipla_com_perna_ganha_e_pendente_usa_prob_1_na_ganha_e_a_atual_na_pendente()
    {
        var b = Bilhete(BetType.Multipla, 100m, ("a", 2.0m), ("b", 3.0m));
        Apurar(b, "a", ResultadoSelecao.Ganha);
        _feed.Definir("b", 3.2m, probJusta: 0.30m);

        _cashout.Cotar(b.Id, _cliente)!.Valor.Should().Be(Esperado(100m * 2.0m * 3.0m * 0.30m)).And.Be(169.20m);
    }

    [Fact]
    public void Perna_devolvida_entra_como_1()
    {
        var b = Bilhete(BetType.Multipla, 50m, ("a", 2.0m), ("b", 3.0m));
        Apurar(b, "a", ResultadoSelecao.Devolvida);
        _feed.Definir("b", 3.0m, probJusta: 0.31m);

        _cashout.Cotar(b.Id, _cliente)!.Valor.Should().Be(Esperado(50m * 3.0m * 0.31m));
    }

    [Fact]
    public void Sem_prob_justa_publicada_usa_o_de_vig_da_porta()
    {
        var b = Bilhete(BetType.Simples, 10m, ("a", 2.0m));
        _feed.Definir("a", 2.0m); // a porta padrao so le a prob. publicada: sem ela, indisponivel (a Ingestao de-viga)

        _cashout.Cotar(b.Id, _cliente)!.Motivo.Should().Be("sem preço justo para o cashout");
    }

    [Fact]
    public void Criar_aposta_usa_a_prob_conjunta_do_modelo_recalculado_agora()
    {
        var b = Bilhete(BetType.CriarAposta, 100m, ("a", 1.9m), ("b", 2.4m));
        // A odd do combo (OddTotal) nao e o produto das pernas: o construtor de teste usou o produto; o valor usa a OddTotal.
        _criarAposta.Probabilidade = 0.21m;

        _cashout.Cotar(b.Id, _cliente)!.Valor.Should().Be(Esperado(100m * b.OddTotal * 0.21m));

        _criarAposta.Probabilidade = null; // jogo comecou: Criar aposta sem cotacao
        _cashout.Cotar(b.Id, _cliente)!.Disponivel.Should().BeFalse();
    }

    // ---------- indisponivel ----------

    [Fact]
    public void Perna_perdida_deixa_o_cashout_indisponivel()
    {
        var b = Bilhete(BetType.Multipla, 100m, ("a", 2.0m), ("b", 3.0m));
        Apurar(b, "a", ResultadoSelecao.Perdida);
        _feed.Definir("b", 3.0m, probJusta: 0.3m);

        var c = _cashout.Cotar(b.Id, _cliente)!;

        c.Disponivel.Should().BeFalse();
        c.Motivo.Should().Be("uma seleção já perdeu");
    }

    [Theory]
    [InlineData("suspenso")]
    [InlineData("sem-preco")]
    [InlineData("aguardando")]
    public void Mercado_suspenso_sem_preco_ou_jogo_encerrado_deixam_indisponivel(string caso)
    {
        var b = Bilhete(BetType.Simples, 100m, ("a", 2.0m));
        switch (caso)
        {
            case "suspenso": _feed.Definir("a", 2.0m, PriceState.Suspended, probJusta: 0.5m); break;
            case "sem-preco": break;
            case "aguardando":
                _feed.Definir("a", 2.0m, probJusta: 0.5m);
                b.Selecoes[0].MarcarAguardandoManual(new PlacarFinal(1, 0, null, null));
                _bancoBilhetes.Db.SaveChanges();
                break;
        }

        _cashout.Cotar(b.Id, _cliente)!.Disponivel.Should().BeFalse();
    }

    [Fact]
    public void Bilhete_de_outro_cliente_nao_e_cotado()
    {
        var b = Bilhete(BetType.Simples, 100m, ("a", 2.0m));
        _cashout.Cotar(b.Id, Guid.NewGuid()).Should().BeNull();
        _cashout.Executar(b.Id, Guid.NewGuid(), 1m, null).Should().BeNull();
    }

    // ---------- execucao ----------

    [Fact]
    public void Executa_credita_uma_vez_e_fecha_o_bilhete()
    {
        var b = Bilhete(BetType.Simples, 100m, ("a", 2.0m));
        _feed.Definir("a", 2.0m, probJusta: 0.5m);
        var c = _cashout.Cotar(b.Id, _cliente)!;

        var r = _cashout.Executar(b.Id, _cliente, c.Valor!.Value, c.Versao)!;
        var repetido = _cashout.Executar(b.Id, _cliente, c.Valor!.Value, c.Versao)!;

        r.Executado.Should().BeTrue();
        r.ValorPago.Should().Be(94.00m);
        repetido.Executado.Should().BeFalse();
        repetido.Motivo.Should().Be(CashoutService.MotivoEncerrada);
        _carteira.SaldoDisponivel(new ClientId(_cliente)).Amount.Should().Be(94.00m);
        _bancoCarteira.Db.Lancamentos.Count(l => l.Tipo == LedgerType.Cashout).Should().Be(1);
        var gravado = _bancoBilhetes.NovoContexto().Bilhetes.Single(x => x.Id == b.Id);
        gravado.Status.Should().Be(StatusBilhete.Cashout);
        gravado.ValorPago.Should().Be(94.00m);
        gravado.LiquidadoEm.Should().Be(T0);
    }

    [Fact]
    public void Se_a_odd_mexeu_recusa_com_valor_mudou_e_devolve_a_cotacao_nova()
    {
        var b = Bilhete(BetType.Simples, 100m, ("a", 2.0m));
        _feed.Definir("a", 2.0m, probJusta: 0.5m);
        var vista = _cashout.Cotar(b.Id, _cliente)!;
        _feed.Definir("a", 2.4m, versao: 2, probJusta: 0.41m);

        var r = _cashout.Executar(b.Id, _cliente, vista.Valor!.Value, vista.Versao)!;

        r.Executado.Should().BeFalse();
        r.Motivo.Should().Be(CashoutService.MotivoValorMudou);
        r.NovaCotacao!.Valor.Should().Be(Esperado(100m * 2.0m * 0.41m));
        r.NovaCotacao.Versao.Should().NotBe(vista.Versao);
        _carteira.SaldoDisponivel(new ClientId(_cliente)).Amount.Should().Be(0m);
        _bancoBilhetes.NovoContexto().Bilhetes.Single(x => x.Id == b.Id).Status.Should().Be(StatusBilhete.Aberto);
    }

    [Fact]
    public void Depois_do_cashout_a_liquidacao_do_jogo_so_registra_a_perna_e_nao_paga()
    {
        var b = Bilhete(BetType.Simples, 100m, ("a", 2.0m));
        _feed.Definir("a", 2.0m, probJusta: 0.5m);
        var c = _cashout.Cotar(b.Id, _cliente)!;
        _cashout.Executar(b.Id, _cliente, c.Valor!.Value, c.Versao);

        var liquidacao = new LiquidacaoService(_bancoBilhetes.Db, _carteira, trava: _trava);
        var r = liquidacao.LiquidarBilhete(b.Id, new Dictionary<SelectionId, SettlementResult> { [new("a")] = SettlementResult.Won }, T0.AddHours(2));

        r.Liquidou.Should().BeFalse();
        _carteira.SaldoDisponivel(new ClientId(_cliente)).Amount.Should().Be(94.00m, "nada de premio por cima do cashout");
    }

    // ---------- corrida com a liquidacao ----------

    [Fact]
    public async Task Cashout_e_liquidacao_ao_mesmo_tempo_nunca_pagam_em_dobro()
    {
        using var arquivos = new BancosEmArquivo();
        var feed = new FeedFalso();
        var trava = new TravaLiquidacao();
        var ids = new List<Guid>();
        using (var db = arquivos.Orquestrador())
        {
            for (var i = 0; i < 25; i++)
            {
                var sel = $"s{i}";
                feed.Definir(sel, 2.0m, probJusta: 0.5m);
                var b = new Bilhete(Guid.NewGuid(), _cliente, $"r{i}", BetType.Simples, 10m, 2.0m, 20m, false, null, T0,
                    [new BilheteSelecao($"jogo-{sel}", $"mkt-{sel}", sel, 2.0m, 1)]);
                db.Bilhetes.Add(b);
                ids.Add(b.Id);
            }
            db.SaveChanges();
        }

        foreach (var (id, i) in ids.Select((id, i) => (id, i)))
        {
            var cashout = Task.Run(() =>
            {
                using var db = arquivos.Orquestrador();
                using var dbCarteira = arquivos.Carteira();
                return Servico(db, new WalletService(dbCarteira), feed, null, trava).Executar(id, _cliente, 9.40m, null)!.Executado;
            });
            var liquidacao = Task.Run(() =>
            {
                using var db = arquivos.Orquestrador();
                using var dbCarteira = arquivos.Carteira();
                return new LiquidacaoService(db, new WalletService(dbCarteira), trava: trava).LiquidarBilhete(id,
                    new Dictionary<SelectionId, SettlementResult> { [new($"s{i}")] = SettlementResult.Won }, T0.AddHours(2)).Liquidou;
            });
            var (fezCashout, liquidou) = (await cashout, await liquidacao);
            (fezCashout ^ liquidou).Should().BeTrue("ou o cliente encerrou, ou o jogo liquidou: nunca os dois, nunca nenhum");
        }

        using var carteira = arquivos.Carteira();
        foreach (var id in ids)
            carteira.Lancamentos.Count(l => l.IdempotencyKey == $"cashout:{id}" || l.IdempotencyKey == $"premio:{id}")
                .Should().Be(1, "um credito so por bilhete");
        using var bilhetes = arquivos.Orquestrador();
        bilhetes.Bilhetes.Count(b => b.Status == StatusBilhete.Cashout || b.Status == StatusBilhete.Ganho).Should().Be(25);
    }

    /// <summary>SQLite em ARQUIVO (conexao por contexto): threads de verdade, cada uma com o seu DbContext, como no app.</summary>
    private sealed class BancosEmArquivo : IDisposable
    {
        private readonly string _orq = Path.Combine(Path.GetTempPath(), $"cashout-orq-{Guid.NewGuid():N}.db");
        private readonly string _cart = Path.Combine(Path.GetTempPath(), $"cashout-cart-{Guid.NewGuid():N}.db");

        public BancosEmArquivo()
        {
            using (var o = Orquestrador()) o.Database.EnsureCreated();
            using (var c = Carteira()) c.Database.EnsureCreated();
        }

        public OrquestradorDbContext Orquestrador() => new(new DbContextOptionsBuilder<OrquestradorDbContext>()
            .UseSqlite($"Data Source={_orq};Default Timeout=30").ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>().Options);

        public CarteiraDbContext Carteira() => new(new DbContextOptionsBuilder<CarteiraDbContext>()
            .UseSqlite($"Data Source={_cart};Default Timeout=30").ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>().Options);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            foreach (var f in new[] { _orq, _cart })
                try { File.Delete(f); } catch (IOException) { }
        }
    }
}
