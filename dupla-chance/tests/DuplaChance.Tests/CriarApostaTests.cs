using DuplaChance.Carteira;
using DuplaChance.BackOffice;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Criar Aposta (bet builder same-game, futebol, pre-jogo): modelo de gols calibrado no 1x2 + O/U do book,
// prob. conjunta pelo placar (nunca produto de odds), margem SGM, validacao, aceite e liquidacao como unidade.
public sealed class CriarApostaTests : IDisposable
{
    // Modelo "verdadeiro" usado para gerar as odds do book (o servico nao o conhece: tem de recupera-lo).
    private static readonly ParametrosModeloGols Verdadeiro = new(1.65, 1.05, -0.06);
    private const decimal Margem1x2 = 0.06m;
    private const decimal MargemTotais = 0.05m;

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly RelogioFixo _relogio = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    private readonly PriceBook _book;
    private readonly AjusteOddsFixo _ajuste = new();
    private readonly CriarApostaOpcoes _opcoes = new();
    private readonly CriarApostaService _servico;
    private readonly WalletService _carteira;
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public CriarApostaTests()
    {
        _book = new PriceBook(_relogio);
        _book.Atualizar(Lote(), _relogio.Agora);
        _servico = new CriarApostaService(_book, _ajuste, Options.Create(_opcoes), _relogio);
        _carteira = new WalletService(_bancoCarteira.Db);
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
    }

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    // ---------- book de teste ----------

    private LoteOdds Lote()
    {
        var jogos = new List<Fixture>();
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        var inicio = _relogio.Agora.AddHours(3);

        void Mercado(string jogo, string tipo, string nome, params (string Opcao, string Rotulo, decimal Odd)[] ops)
        {
            var mid = new MarketId($"{jogo}:{tipo}");
            mercados.Add(new Market(mid, new FixtureId(jogo), tipo, nome, PriceState.Open));
            foreach (var (op, rot, odd) in ops)
            {
                var sid = new SelectionId($"{mid.Value}:{op}");
                selecoes.Add(new Selection(sid, mid, rot));
                precos.Add(new Price(sid, odd, PriceState.Open, 1, _relogio.Agora));
            }
        }

        foreach (var (jogo, casa, fora) in new[] { ("fla-cor", "Flamengo", "Corinthians"), ("pal-sao", "Palmeiras", "São Paulo") })
        {
            jogos.Add(new Fixture(new FixtureId(jogo), "simulado:soccer_brazil_campeonato", casa, fora, inicio, FixtureStatus.Scheduled, Liga: "Brasileirão"));
            var m = ModeloGols.Matriz(Verdadeiro);
            var (pc, pe, pf) = ModeloGols.Resultado(m);
            Mercado(jogo, "1x2", "Resultado",
                ("casa", casa, Odd(pc, Margem1x2)), ("empate", "Empate", Odd(pe, Margem1x2)), ("fora", fora, Odd(pf, Margem1x2)));
            foreach (var l in new[] { 1.5, 2.5, 3.5 })
            {
                var pm = ModeloGols.Mais(m, l);
                Mercado(jogo, $"total_gols_{l:0.0}".Replace(',', '.'), $"Total de gols {l:0.0}".Replace(',', '.'),
                    ("mais", $"Mais de {l}", Odd(pm, MargemTotais)), ("menos", $"Menos de {l}", Odd(1 - pm, MargemTotais)));
            }
            // Linhas inteiras (podem devolver) e mercados fora do escopo do Criar Aposta.
            Mercado(jogo, "total_gols_3", "Total de gols 3", ("mais", "Mais de 3", 2.60m), ("menos", "Menos de 3", 1.55m));
            Mercado(jogo, "handicap_-1", "Handicap -1", ("casa", $"{casa} -1", 2.40m), ("fora", $"{fora} +1", 1.60m));
            Mercado(jogo, "handicap_-0.75", "Handicap -0.75", ("casa", $"{casa} -0.75", 2.10m), ("fora", $"{fora} +0.75", 1.75m));
            Mercado(jogo, "ambas_marcam", "Ambas marcam", ("sim", "Sim", 1.85m), ("nao", "Não", 1.95m));
            Mercado(jogo, "escanteios_9.5", "Escanteios 9.5", ("mais", "Mais de 9.5", 1.90m), ("menos", "Menos de 9.5", 1.90m));
            // Mercados derivados do placar (o modelo precifica junto: entram no same-game ampliado).
            Mercado(jogo, "dupla_chance", "Dupla chance",
                ("1x", $"{casa} ou empate", Odd(pc + pe, Margem1x2)), ("12", $"{casa} ou {fora}", Odd(pc + pf, Margem1x2)),
                ("x2", $"Empate ou {fora}", Odd(pe + pf, Margem1x2)));
            Mercado(jogo, "par_impar", "Par ou ímpar", ("par", "Par", 1.90m), ("impar", "Ímpar", 1.90m));
            Mercado(jogo, "total_casa_1.5", $"Total de gols {casa} 1.5", ("mais", "Mais de 1.5", 2.60m), ("menos", "Menos de 1.5", 1.48m));
            Mercado(jogo, "cartoes_total_4.5", "Cartões 4.5", ("mais", "Mais de 4.5", 1.90m), ("menos", "Menos de 4.5", 1.90m));
        }
        return new LoteOdds(jogos, mercados, selecoes, precos);
    }

    private static decimal Odd(double p, decimal margem) => Math.Round(1m / ((decimal)p * (1m + margem)), 3);

    private static SelectionId S(string id) => new(id);

    private CotacaoCriarAposta Cotar(params string[] ids)
    {
        var r = _servico.Cotar(ids.Select(S).ToList());
        r.Motivo.Should().BeNull();
        return r.Cotacao!;
    }

    private string? Recusa(params string[] ids)
    {
        var r = _servico.Cotar(ids.Select(S).ToList());
        r.Cotacao.Should().BeNull();
        return r.Motivo;
    }

    private (decimal PCasa, decimal PEmpate, decimal PFora, decimal Overround) DeVig1x2()
    {
        var o = new[] { "casa", "empate", "fora" }.Select(op => 1m / _book.ObterPreco(S($"fla-cor:1x2:{op}"))!.Odd).ToArray();
        var soma = o.Sum();
        return (o[0] / soma, o[1] / soma, o[2] / soma, soma - 1m);
    }

    // ---------- 1) modelo de gols ----------

    [Fact]
    public void Calibracao_reproduz_exatamente_1x2_e_over_gerados_por_parametros_conhecidos()
    {
        var m = ModeloGols.Matriz(Verdadeiro);
        var (c, e, f) = ModeloGols.Resultado(m);
        var totais = new[] { 1.5, 2.5, 3.5 }.Select(l => new CalibracaoModeloGols.LinhaTotal(l, ModeloGols.Mais(m, l), l == 2.5 ? 1 : 0.5)).ToList();

        var p = CalibracaoModeloGols.Calibrar(c, e, f, totais);
        var m2 = ModeloGols.Matriz(p);
        var (c2, e2, f2) = ModeloGols.Resultado(m2);

        c2.Should().BeApproximately(c, 1e-5);
        e2.Should().BeApproximately(e, 1e-5);
        f2.Should().BeApproximately(f, 1e-5);
        foreach (var t in totais) ModeloGols.Mais(m2, t.Linha).Should().BeApproximately(t.PMais, 1e-5);
        p.LambdaCasa.Should().BeApproximately(Verdadeiro.LambdaCasa, 0.01);
        p.LambdaFora.Should().BeApproximately(Verdadeiro.LambdaFora, 0.01);
        p.Rho.Should().BeApproximately(Verdadeiro.Rho, 0.02);
    }

    [Fact]
    public void Matriz_de_placares_soma_1_e_cobre_0_a_10()
    {
        var m = ModeloGols.Matriz(Verdadeiro);
        m.GetLength(0).Should().Be(11);
        m.GetLength(1).Should().Be(11);
        m.Cast<double>().Sum().Should().BeApproximately(1.0, 1e-12);
        m.Cast<double>().Should().OnlyContain(x => x >= 0);
    }

    [Fact]
    public void Modelo_calibrado_no_book_reproduz_as_probs_justas_de_1x2_e_over_2_5()
    {
        var (modelo, margem) = _servico.Calibracao(_book.ObterJogo(new FixtureId("fla-cor"))!)!.Value;
        var m = ModeloGols.Matriz(modelo);
        var (c, e, f) = ModeloGols.Resultado(m);
        var (pc, pe, pf, overround) = DeVig1x2();

        c.Should().BeApproximately((double)pc, 0.002);
        e.Should().BeApproximately((double)pe, 0.002);
        f.Should().BeApproximately((double)pf, 0.002);
        double om = (double)(1m / _book.ObterPreco(S("fla-cor:total_gols_2.5:mais"))!.Odd),
               ou = (double)(1m / _book.ObterPreco(S("fla-cor:total_gols_2.5:menos"))!.Odd);
        ModeloGols.Mais(m, 2.5).Should().BeApproximately(om / (om + ou), 0.002);
        margem.Should().Be(overround);
    }

    // ---------- 2) pricer SGM: correlacao e margem ----------

    [Fact]
    public void Casa_mais_over_tem_prob_conjunta_maior_que_o_produto_ingenuo_e_odd_menor()
    {
        var c = Cotar("fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais");
        var m = ModeloGols.Matriz(c.Modelo);
        var pCasa = ModeloGols.Resultado(m).Casa;
        var pOver = ModeloGols.Mais(m, 2.5);

        ((double)c.Probabilidade).Should().BeGreaterThan(pCasa * pOver * 1.03, "vitoria do mandante e jogo de gols andam juntos");
        var oddJustaConjunta = 1 / (double)c.Probabilidade;
        oddJustaConjunta.Should().BeLessThan(1 / (pCasa * pOver));
        var produtoIngenuo = c.Pernas.Aggregate(1m, (a, p) => a * p.OddReferencia);
        c.Odd.Should().BeLessThan(produtoIngenuo, "nunca multiplica odds de pernas do mesmo jogo");
    }

    [Fact]
    public void Prob_conjunta_e_a_soma_dos_placares_em_que_todas_ganham()
    {
        var c = Cotar("fla-cor:1x2:casa", "fla-cor:ambas_marcam:sim", "fla-cor:total_gols_3.5:menos");
        var m = ModeloGols.Matriz(c.Modelo);
        // casa vence, ambas marcam e no maximo 3 gols: so 2-1.
        ((double)c.Probabilidade).Should().BeApproximately(m[2, 1], 1e-6);
    }

    [Fact]
    public void Margem_SGM_e_a_do_1x2_mais_os_pontos_configurados_e_o_fator_global_vem_depois()
    {
        var overround = DeVig1x2().Overround;
        var c = Cotar("fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais");

        c.Margem.Should().Be(Math.Round(overround + 0.03m, 6));
        var esperado = Math.Max(1.01m, Math.Floor(100m / ((decimal)(double)c.Probabilidade * (1m + c.Margem))) / 100m);
        c.OddBase.Should().BeApproximately(esperado, 0.011m);
        c.OddBase.Should().Be(ModeloGols.OddComMargem((double)c.Probabilidade, c.Margem));
        c.Odd.Should().Be(c.OddBase, "fator global zero");

        _ajuste.Fator = 10m;
        var comFator = Cotar("fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais");
        comFator.OddBase.Should().Be(c.OddBase);
        comFator.Odd.Should().Be(FatorOdds.Aplicar(c.OddBase, 10m));

        _opcoes.PontosMargem = 0.05m;
        var maisMargem = Cotar("fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais");
        maisMargem.Margem.Should().Be(Math.Round(overround + 0.05m, 6));
        maisMargem.OddBase.Should().BeLessThan(c.OddBase);
    }

    [Fact]
    public void Placar_exato_sintetico_entra_precificado_pelo_modelo()
    {
        var c = Cotar("fla-cor:1x2:casa", "fla-cor:placar_exato:2-0");
        var m = ModeloGols.Matriz(c.Modelo);
        ((double)c.Probabilidade).Should().BeApproximately(m[2, 0], 1e-6);
        c.Pernas.Should().Contain(p => p.SelectionId.Value == "fla-cor:placar_exato:2-0" && p.MarketId.Value == "fla-cor:placar_exato");
    }

    // ---------- 3) escopo e validacao server-side ----------

    [Fact]
    public void Pernas_incompativeis_sao_recusadas()
    {
        Recusa("fla-cor:1x2:casa", "fla-cor:placar_exato:0-1").Should().Contain("incompatíveis");
        Recusa("fla-cor:total_gols_2.5:mais", "fla-cor:ambas_marcam:nao", "fla-cor:placar_exato:1-0").Should().Contain("incompatíveis");
    }

    [Fact]
    public void Pernas_de_jogos_diferentes_sao_recusadas()
        => Recusa("fla-cor:1x2:casa", "pal-sao:total_gols_2.5:mais").Should().Contain("UM jogo");

    [Fact]
    public void Mercados_do_modelo_entram_no_bloco_same_game_com_a_correlacao_do_placar()
    {
        // Dupla chance + over: o modelo cota junto (soma de P(i,j) onde as duas ganham), nunca o produto.
        var c = Cotar("fla-cor:dupla_chance:1x", "fla-cor:total_gols_2.5:mais");
        var m = ModeloGols.Matriz(_servico.Calibracao(_book.ObterJogo(new FixtureId("fla-cor"))!)!.Value.Modelo);
        var esperado = 0.0;
        for (var i = 0; i <= ModeloGols.MaxGols; i++)
            for (var j = 0; j <= ModeloGols.MaxGols; j++)
                if (i >= j && i + j > 2) esperado += m[i, j];
        ((double)c.Probabilidade).Should().BeApproximately(esperado, 1e-6);

        Cotar("fla-cor:dupla_chance:x2", "fla-cor:par_impar:par", "fla-cor:total_casa_1.5:menos").Pernas.Should().HaveCount(3);
        Cotar("fla-cor:1x2:casa", "fla-cor:placar_exato:outro").Pernas.Should().Contain(p => p.Rotulo == "Outro placar");
        // Incompativeis pelo placar: recusa com motivo.
        Recusa("fla-cor:dupla_chance:x2", "fla-cor:1x2:casa").Should().Contain("incompatíveis");
    }

    [Fact]
    public void Escanteios_cartoes_e_linhas_de_quarto_seguem_fora_do_builder_com_a_dica()
    {
        Recusa("fla-cor:dupla_chance:1x", "fla-cor:escanteios_9.5:mais").Should().Contain("não entra no Criar Aposta").And.Contain("escanteios");
        Recusa("fla-cor:1x2:casa", "fla-cor:cartoes_total_4.5:mais").Should().Contain("não entra no Criar Aposta");
    }

    [Fact]
    public void Escanteios_e_linhas_de_quarto_nao_entram_no_builder()
    {
        Recusa("fla-cor:1x2:casa", "fla-cor:escanteios_9.5:mais").Should().Contain("não entra no Criar Aposta");
        Recusa("fla-cor:1x2:casa", "fla-cor:handicap_-0.75:casa").Should().Contain("não entra no Criar Aposta");
    }

    [Fact]
    public void Limites_de_pernas_mercado_repetido_e_jogo_iniciado()
    {
        Recusa("fla-cor:1x2:casa").Should().Contain("pelo menos duas");
        Recusa("fla-cor:1x2:casa", "fla-cor:1x2:empate").Should().Contain("uma seleção por mercado");
        Recusa("fla-cor:1x2:casa", "fla-cor:1x2:casa").Should().Contain("repetida");

        _opcoes.MaxPernas = 2;
        Recusa("fla-cor:1x2:casa", "fla-cor:total_gols_1.5:mais", "fla-cor:ambas_marcam:sim").Should().Contain("no máximo 2");
        _opcoes.MaxPernas = 8;

        _relogio.Agora = _relogio.Agora.AddHours(4);
        Recusa("fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais").Should().Contain("pré-jogo");
    }

    [Fact]
    public void Odd_combinada_abaixo_da_minima_e_recusada()
    {
        _opcoes.OddMinima = 50m; // minima configuravel: acima da odd do combo -> recusa
        Recusa("fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais").Should().Contain("abaixo da mínima");
    }

    // ---------- 4) aceite e liquidacao como unidade ----------

    private readonly ParametrosRisco _risco = new();

    private BetAcceptanceService Aceitacao() => new(
        _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), new PriceBookOddsPort(_book, _ajuste),
        new RiskEvaluator(Options.Create(_risco)), _carteira, _relogio, criarAposta: _servico);

    private PlacementResult Apostar(decimal valor, decimal? oddVista, params string[] ids)
        => Aceitacao().Apostar(new BetSlipInput(
            _cliente, BetType.CriarAposta,
            ids.Select(id => new BetSelectionInput(new FixtureId("fla-cor"), new MarketId(id[..id.LastIndexOf(':')]), S(id), 1m, 1)).ToList(),
            new Money(valor), $"req-{Guid.NewGuid():N}", oddVista));

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;

    private Bilhete Liquidar(int casa, int fora, string jogo = "fla-cor")
    {
        new LiquidacaoService(_bancoBilhetes.NovoContexto(), new WalletService(_bancoCarteira.NovoContexto()))
            .LiquidarJogo(new JogoEncerrado(new FixtureId(jogo), casa, fora, StatusEncerramento.Encerrado), _relogio.Agora.AddHours(5));
        return _bancoBilhetes.NovoContexto().Bilhetes.Include(b => b.Selecoes).Single();
    }

    [Fact]
    public void Aceite_grava_bilhete_same_game_na_odd_combinada_com_os_parametros_do_modelo()
    {
        var ids = new[] { "fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais" };
        var c = Cotar(ids);

        Apostar(10m, c.Odd + 0.05m, ids).Motivo.Should().Be("odd mudou");
        Apostar(10m, null, ids).Status.Should().Be(PlacementStatus.Recusada);
        Saldo().Should().Be(500m);

        var r = Apostar(10m, c.Odd, ids);
        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(c.Odd);
        r.RetornoPossivel.Should().Be(new Money(Math.Round(10m * c.Odd, 2)));
        Saldo().Should().Be(490m);

        var b = _bancoBilhetes.NovoContexto().Bilhetes.Include(x => x.Selecoes).Single();
        b.Tipo.Should().Be(BetType.CriarAposta);
        b.OddTotal.Should().Be(c.Odd);
        b.OddBaseCombinada.Should().Be(c.OddBase);
        b.MargemCombinada.Should().Be(c.Margem);
        b.ModeloCombinada.Should().Be(c.Modelo);
        b.Selecoes.Should().HaveCount(2).And.OnlyContain(s => s.FixtureId == "fla-cor");
    }

    [Fact]
    public void Aceite_recusa_criar_aposta_com_pernas_de_jogos_diferentes_ou_fora_do_escopo()
    {
        Apostar(10m, 3m, "fla-cor:1x2:casa", "pal-sao:total_gols_2.5:mais").Motivo.Should().Contain("UM jogo");
        Apostar(10m, 3m, "fla-cor:1x2:casa", "fla-cor:escanteios_9.5:mais").Motivo.Should().Contain("não entra no Criar Aposta");
        _bancoBilhetes.NovoContexto().Bilhetes.Should().BeEmpty();
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Liquida_como_unidade_todas_ganham_paga_na_odd_SGM_e_e_idempotente()
    {
        var ids = new[] { "fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais" };
        var odd = Cotar(ids).Odd;
        Apostar(10m, odd, ids).Status.Should().Be(PlacementStatus.Aceita);

        var b = Liquidar(2, 1);
        b.Status.Should().Be(StatusBilhete.Ganho);
        b.ValorPago.Should().Be(Math.Round(10m * odd, 2));
        Saldo().Should().Be(490m + Math.Round(10m * odd, 2));

        Liquidar(2, 1);
        Saldo().Should().Be(490m + Math.Round(10m * odd, 2), "premio nao e pago duas vezes");
    }

    [Fact]
    public void Liquida_como_unidade_qualquer_perna_perdida_perde_o_bilhete()
    {
        var ids = new[] { "fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais" };
        Apostar(10m, Cotar(ids).Odd, ids).Status.Should().Be(PlacementStatus.Aceita);

        var b = Liquidar(1, 0); // casa ganha, under: perde
        b.Status.Should().Be(StatusBilhete.Perdido);
        b.ValorPago.Should().Be(0m);
        Saldo().Should().Be(490m);
    }

    [Fact]
    public void Perna_anulada_reprecifica_o_combo_nas_restantes_com_o_mesmo_modelo_margem_e_fator()
    {
        _ajuste.Fator = 10m;
        var ids = new[] { "fla-cor:handicap_-1:casa", "fla-cor:total_gols_1.5:mais" };
        var c = Cotar(ids);
        Apostar(10m, c.Odd, ids).Status.Should().Be(PlacementStatus.Aceita);

        var b = Liquidar(2, 1); // handicap -1: 2-1-1 = 0 -> devolve; over 1.5 ganha
        b.Selecoes.Single(s => s.MarketId == "fla-cor:handicap_-1").Resultado.Should().Be(SettlementResult.Void);

        var pOver = ModeloGols.Mais(ModeloGols.Matriz(c.Modelo), 1.5);
        var baseRestante = ModeloGols.OddComMargem(pOver, c.Margem);
        var esperado = Math.Min(c.Odd, Math.Round(baseRestante * (c.Odd / c.OddBase), 2, MidpointRounding.AwayFromZero));
        b.Status.Should().Be(StatusBilhete.Ganho);
        b.ValorPago.Should().Be(Math.Round(10m * esperado, 2, MidpointRounding.AwayFromZero));
        b.ValorPago.Should().BeLessThan(Math.Round(10m * c.Odd, 2), "a perna anulada sai do combo");
        esperado.Should().BeApproximately(FatorOdds.Aplicar(baseRestante, 10m), 0.02m);
    }

    [Fact]
    public void Bloco_com_dupla_chance_e_perna_anulada_reprecifica_pelo_modelo_ampliado()
    {
        var ids = new[] { "fla-cor:handicap_-1:casa", "fla-cor:dupla_chance:1x" };
        var c = Cotar(ids);
        Apostar(10m, c.Odd, ids).Status.Should().Be(PlacementStatus.Aceita);

        var b = Liquidar(2, 1); // handicap -1 devolve; dupla chance 1x ganha
        var m = ModeloGols.Matriz(c.Modelo);
        var p1x = ModeloGols.ProbabilidadeMercado(m, "dupla_chance", "1x")!.Value;
        var esperado = Math.Min(c.Odd, Math.Round(ModeloGols.OddComMargem(p1x, c.Margem) * (c.Odd / c.OddBase), 2, MidpointRounding.AwayFromZero));
        b.Status.Should().Be(StatusBilhete.Ganho);
        esperado.Should().BeGreaterThan(1m);
        b.ValorPago.Should().Be(Math.Round(10m * esperado, 2, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public void Todas_as_pernas_anuladas_devolvem_o_valor()
    {
        var ids = new[] { "fla-cor:handicap_-1:casa", "fla-cor:total_gols_3:mais" };
        Apostar(10m, Cotar(ids).Odd, ids).Status.Should().Be(PlacementStatus.Aceita);

        var b = Liquidar(2, 1); // handicap -1 e total 3: ambas devolvem
        b.Status.Should().Be(StatusBilhete.Devolvido);
        b.ValorPago.Should().Be(10m);
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Placar_exato_sintetico_e_liquidado_pelo_placar_final()
    {
        var ids = new[] { "fla-cor:1x2:casa", "fla-cor:placar_exato:2-0" };
        var odd = Cotar(ids).Odd;
        Apostar(10m, odd, ids).Status.Should().Be(PlacementStatus.Aceita);

        var b = Liquidar(2, 0);
        b.Status.Should().Be(StatusBilhete.Ganho);
        b.ValorPago.Should().Be(Math.Round(10m * odd, 2));
    }

    // ---------- 5) bilhete de PERNAS: simples + blocos same-game numa aposta so ----------

    private static readonly string[] BlocoFla = ["fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais"];
    private const string PalCasa = "pal-sao:1x2:casa";

    private decimal OddBook(string id) => _book.ObterPreco(S(id))!.Odd;

    /// <summary>Pernas: ("bloco", ids, odd vista do bloco) ou ("simples", [id], odd vista).</summary>
    private PlacementResult ApostarPernas(decimal valor, BetType tipo, params (string? Bloco, string[] Ids, decimal Odd)[] pernas)
        => Aceitacao().Apostar(new BetSlipInput(
            _cliente, tipo,
            pernas.SelectMany(p => p.Ids.Select(id => new BetSelectionInput(
                new FixtureId(id[..id.IndexOf(':')]), new MarketId(id[..id.LastIndexOf(':')]), S(id),
                p.Bloco is null ? p.Odd : 1m, 1, p.Bloco, p.Bloco is null ? null : p.Odd))).ToList(),
            new Money(valor), $"req-{Guid.NewGuid():N}"));

    [Fact]
    public void Teto_de_pagamento_barra_o_Criar_Aposta_e_o_bilhete_de_pernas_com_mensagem_clara()
    {
        _risco.TetoRetornoPorBilhete = 20m; // teto baixo para o teste: odds ~3+ x 10 passam de 20
        var ids = new[] { "fla-cor:1x2:casa", "fla-cor:total_gols_2.5:mais" };
        var sgm = Apostar(10m, Cotar(ids).Odd, ids);
        sgm.Status.Should().Be(PlacementStatus.Recusada);
        sgm.Motivo.Should().Contain("acima do teto de pagamento").And.Contain("aposte no máximo");

        var bloco = Cotar(BlocoFla).Odd;
        var pernas = ApostarPernas(10m, BetType.Multipla, ("fla-cor", BlocoFla, bloco), (null, [PalCasa], OddBook(PalCasa)));
        pernas.Status.Should().Be(PlacementStatus.Recusada);
        pernas.Motivo.Should().Contain("acima do teto de pagamento");

        _risco.TetoRetornoPorBilhete = 50_000m;
        _risco.TetoOddCombinada = 2m;
        Apostar(10m, Cotar(ids).Odd, ids).Motivo.Should().Contain("odd combinada").And.Contain("teto de pagamento (2)");
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Pernas_odd_total_e_o_produto_das_pernas_com_o_bloco_na_odd_combinada()
    {
        var bloco = Cotar(BlocoFla).Odd;
        var simples = OddBook(PalCasa);

        var r = ApostarPernas(10m, BetType.Multipla, ("fla-cor", BlocoFla, bloco), (null, [PalCasa], simples));

        r.Status.Should().Be(PlacementStatus.Aceita);
        r.OddTotal.Should().Be(bloco * simples);
        r.RetornoPossivel.Should().Be(new Money(Math.Round(10m * bloco * simples, 2, MidpointRounding.AwayFromZero)));
        Saldo().Should().Be(490m);

        var b = _bancoBilhetes.NovoContexto().Bilhetes.Include(x => x.Selecoes).Single();
        b.Tipo.Should().Be(BetType.Multipla);
        b.Selecoes.Where(x => x.PernaSameGame == 1).Select(x => x.SelectionId).Should().BeEquivalentTo(BlocoFla);
        b.Selecoes.Where(x => x.PernaSameGame == 1).Should().OnlyContain(x => x.OddPerna == bloco && x.ModeloPerna != null);
        b.Selecoes.Single(x => x.PernaSameGame == null).SelectionId.Should().Be(PalCasa);
    }

    [Fact]
    public void Pernas_rotulo_automatico_um_bloco_so_e_Simples()
    {
        var r = ApostarPernas(10m, BetType.Multipla, ("fla-cor", BlocoFla, Cotar(BlocoFla).Odd));
        r.Status.Should().Be(PlacementStatus.Aceita);
        _bancoBilhetes.NovoContexto().Bilhetes.Single().Tipo.Should().Be(BetType.Simples);
    }

    [Fact]
    public void Pernas_odd_do_bloco_ou_da_simples_diferente_da_vista_e_odd_mudou()
    {
        var bloco = Cotar(BlocoFla).Odd;
        var simples = OddBook(PalCasa);
        ApostarPernas(10m, BetType.Multipla, ("fla-cor", BlocoFla, bloco + 0.05m), (null, [PalCasa], simples)).Motivo.Should().Be("odd mudou");
        ApostarPernas(10m, BetType.Multipla, ("fla-cor", BlocoFla, bloco), (null, [PalCasa], simples + 0.05m)).Motivo.Should().Be("odd mudou");

        // O book mexe no 1x2 do jogo do bloco: a re-cotacao muda a odd do bloco -> odd mudou.
        _book.Atualizar(new LoteOdds([], [], [], [new Price(S("fla-cor:1x2:casa"), OddBook("fla-cor:1x2:casa") + 0.20m, PriceState.Open, 2, _relogio.Agora)]), _relogio.Agora);
        Cotar(BlocoFla).Odd.Should().NotBe(bloco);
        ApostarPernas(10m, BetType.Multipla, ("fla-cor", BlocoFla, bloco), (null, [PalCasa], simples)).Motivo.Should().Be("odd mudou");

        Saldo().Should().Be(500m);
        _bancoBilhetes.NovoContexto().Bilhetes.Should().BeEmpty();
    }

    [Fact]
    public void Pernas_um_jogo_so_pode_estar_em_uma_perna_e_o_bloco_segue_o_escopo_do_Criar_aposta()
    {
        var bloco = Cotar(BlocoFla).Odd;
        ApostarPernas(10m, BetType.Multipla, ("fla-cor", BlocoFla, bloco), (null, ["fla-cor:ambas_marcam:sim"], 1.85m))
            .Motivo.Should().Be(BetAcceptanceService.MotivoJogoEmDuasPernas("Flamengo x Corinthians"));
        ApostarPernas(10m, BetType.Multipla, ("fla-cor", ["fla-cor:1x2:casa", "fla-cor:escanteios_9.5:mais"], 3m), (null, [PalCasa], OddBook(PalCasa)))
            .Motivo.Should().Contain("não entra no Criar Aposta");
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Pernas_risco_e_avaliado_sobre_a_odd_total()
    {
        var bloco = Cotar(BlocoFla).Odd;
        var simples = OddBook(PalCasa);
        _risco.TetoOddCombinada = bloco * simples - 0.5m; // cada perna passa; o produto nao
        ApostarPernas(10m, BetType.Multipla, ("fla-cor", BlocoFla, bloco), (null, [PalCasa], simples))
            .Status.Should().NotBe(PlacementStatus.Aceita);
    }

    private (decimal Bloco, decimal Simples) ApostarBlocoMaisSimples(string[] bloco, string simples)
    {
        var (oddBloco, oddSimples) = (Cotar(bloco).Odd, OddBook(simples));
        ApostarPernas(10m, BetType.Multipla, ("fla-cor", bloco, oddBloco), (null, [simples], oddSimples)).Status.Should().Be(PlacementStatus.Aceita);
        return (oddBloco, oddSimples);
    }

    [Fact]
    public void Pernas_ganha_so_se_todas_ganham_e_nao_paga_em_dobro()
    {
        var (bloco, simples) = ApostarBlocoMaisSimples(BlocoFla, PalCasa);

        Liquidar(2, 1).Status.Should().Be(StatusBilhete.Aberto, "falta a perna do Palmeiras");
        var b = Liquidar(1, 0, "pal-sao");
        var premio = Math.Round(10m * bloco * simples, 2, MidpointRounding.AwayFromZero);
        b.Status.Should().Be(StatusBilhete.Ganho);
        b.ValorPago.Should().Be(premio);
        Saldo().Should().Be(490m + premio);

        Liquidar(1, 0, "pal-sao");
        Liquidar(2, 1);
        Saldo().Should().Be(490m + premio, "premio:{bilhete} uma vez so");
    }

    [Fact]
    public void Pernas_mercado_perdido_no_bloco_perde_o_bilhete_na_hora()
    {
        ApostarBlocoMaisSimples(BlocoFla, PalCasa);
        var b = Liquidar(1, 0); // casa ganha, mas o over perde: o bloco perde, mesmo com o Palmeiras pendente
        b.Status.Should().Be(StatusBilhete.Perdido);
        b.ValorPago.Should().Be(0m);
        Saldo().Should().Be(490m);
    }

    [Fact]
    public void Pernas_simples_perdida_perde_o_bilhete_mesmo_com_o_bloco_pendente()
    {
        ApostarBlocoMaisSimples(BlocoFla, PalCasa);
        Liquidar(0, 1, "pal-sao").Status.Should().Be(StatusBilhete.Perdido);
    }

    [Fact]
    public void Pernas_mercado_anulado_no_bloco_reprecifica_o_bloco_nas_restantes()
    {
        string[] bloco = ["fla-cor:handicap_-1:casa", "fla-cor:total_gols_1.5:mais"];
        var c = Cotar(bloco);
        var (_, simples) = ApostarBlocoMaisSimples(bloco, PalCasa);

        Liquidar(2, 1); // handicap -1 devolve; over 1.5 ganha
        var b = Liquidar(1, 0, "pal-sao");

        var reprecificada = Math.Min(c.Odd, Math.Round(
            ModeloGols.OddComMargem(ModeloGols.Mais(ModeloGols.Matriz(c.Modelo), 1.5), c.Margem) * (c.Odd / c.OddBase), 2, MidpointRounding.AwayFromZero));
        reprecificada.Should().BeLessThan(c.Odd);
        b.Status.Should().Be(StatusBilhete.Ganho);
        b.ValorPago.Should().Be(Math.Round(10m * reprecificada * simples, 2, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public void Pernas_bloco_todo_anulado_entra_com_fator_1()
    {
        var (_, simples) = ApostarBlocoMaisSimples(["fla-cor:handicap_-1:casa", "fla-cor:total_gols_3:mais"], PalCasa);
        Liquidar(2, 1); // os dois devolvem
        var b = Liquidar(1, 0, "pal-sao");
        b.Status.Should().Be(StatusBilhete.Ganho);
        b.ValorPago.Should().Be(Math.Round(10m * simples, 2, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public void Pernas_todas_anuladas_devolvem_o_valor()
    {
        ApostarBlocoMaisSimples(["fla-cor:handicap_-1:casa", "fla-cor:total_gols_3:mais"], "pal-sao:total_gols_3:mais");
        Liquidar(2, 1);
        var b = Liquidar(2, 1, "pal-sao");
        b.Status.Should().Be(StatusBilhete.Devolvido);
        b.ValorPago.Should().Be(10m);
        Saldo().Should().Be(500m);
    }

    [Fact]
    public void Pernas_calculo_puro_bloco_como_unidade()
    {
        // Sem banco: o CalculoPernas resolve cada bloco e multiplica as pernas.
        var b = new Bilhete(Guid.NewGuid(), Guid.NewGuid(), "r", BetType.Multipla, 10m, 6m, 60m, false, null, _relogio.Agora,
        [
            Sel("fla-cor:1x2:casa", 1, 3m), Sel("fla-cor:total_gols_2.5:mais", 1, 3m), Sel("pal-sao:1x2:casa", null, 2m),
        ]);
        CalculoPernas.Pernas(b).Should().HaveCount(2);
        CalculoPernas.Calcular(b).Status.Should().Be(StatusBilhete.Aberto);

        foreach (var s in b.Selecoes) s.Apurar(ResultadoSelecao.Ganha, null);
        CalculoPernas.Calcular(b).Should().Be((StatusBilhete.Ganho, 60m));

        static BilheteSelecao Sel(string id, int? bloco, decimal odd)
        {
            var s = new BilheteSelecao(id[..id.IndexOf(':')], id[..id.LastIndexOf(':')], id, bloco is null ? odd : 1.5m, 0);
            if (bloco is { } k) s.DefinirPernaSameGame(k, Verdadeiro, 0.09m, odd, odd);
            return s;
        }
    }
}
