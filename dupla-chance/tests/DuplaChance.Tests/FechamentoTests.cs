using DuplaChance.Carteira;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// Fechamento semanal: casos 7 a 11 da secao 6 de docs/especificacao-livro-caixa.md e os dois
// exemplos de carry-forward (A e B). Os bilhetes sao um IBilheteConsulta falso: o teste diz
// quanto ha em bilhetes abertos e qual foi o resultado liquidado da semana.
public sealed class FechamentoTests : IDisposable
{
    // Corte: domingo, 23:59, horario de Brasilia. A semana comeca no corte anterior.
    private static readonly DateTimeOffset Corte = new(2026, 11, 15, 23, 59, 0, TimeSpan.FromHours(-3));
    private static readonly DateTimeOffset Inicio = Corte.AddDays(-7);

    private sealed class BilhetesFalsos : IBilheteConsulta
    {
        public decimal SomaAbertos { get; set; }
        public decimal Resultado { get; set; }

        public Money SomaStakesAbertos(ClientId cliente, DateTimeOffset corte) => new(SomaAbertos);
        public Money ResultadoLiquidado(ClientId cliente, DateTimeOffset inicio, DateTimeOffset corte) => new(Resultado);
    }

    private readonly CarteiraDbTeste _banco = new();
    private readonly BilhetesFalsos _bilhetes = new();
    private readonly RelogioFixo _relogio = new(Corte.AddDays(-2)); // os lancamentos nascem na sexta
    private readonly CarteiraDbContext _db;
    private readonly WalletService _carteira;
    private readonly FechamentoService _fechamento;
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public FechamentoTests()
    {
        _db = _banco.Db;
        _carteira = new WalletService(_db, _relogio);
        _fechamento = new FechamentoService(_db, _bilhetes);
    }

    public void Dispose() => _banco.Dispose();

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;
    private EstadoConta Estado() => _db.Contas.Single(c => c.ClientId == _cliente.Value).Estado;
    private List<Pendencia> Pendencias() => _db.Pendencias.Where(p => p.ClientId == _cliente.Value).ToList();

    private void Liberar(decimal valor, string chave) => _carteira.LiberarCredito(_cliente, new Money(valor), chave);
    private void Apostar(decimal valor, string chave) => _carteira.ReservarAposta(_cliente, new Money(valor), chave);
    private void Premiar(decimal valor, string chave)
        => _carteira.CreditarPremio(_cliente, new Money(valor), chave, _relogio.GetUtcNow());

    private FechamentoResultado Fechar(decimal somaAbertos, decimal resultado, DateTimeOffset? corte = null)
    {
        _bilhetes.SomaAbertos = somaAbertos;
        _bilhetes.Resultado = resultado;
        var c = corte ?? Corte;
        return _fechamento.FecharSemana(_cliente, c.AddDays(-7), c);
    }

    /// <summary>Liberou 500, perdeu 300 (saldo 200) e fechou: conta Pendente, pendencia de 300.</summary>
    private FechamentoResultado SemanaPerdedoraFechada()
    {
        Liberar(500m, "credito:1");
        Apostar(300m, "aposta:A"); // perdida: nao entra premio
        Saldo().Should().Be(200m);
        return Fechar(somaAbertos: 0m, resultado: -300m);
    }

    // ---------- casos 7 a 11 (sem bilhete aberto no corte) ----------

    [Fact] // caso 7
    public void Semana_perdedora_zera_o_saldo_cria_pendencia_e_deixa_a_conta_pendente()
    {
        var r = SemanaPerdedoraFechada();

        Saldo().Should().Be(0m);
        Estado().Should().Be(EstadoConta.Pendente);

        var pendencia = Pendencias().Should().ContainSingle().Subject;
        pendencia.Valor.Should().Be(300m);
        pendencia.Status.Should().Be(StatusPendencia.Aberta);
        pendencia.CriadaEm.Should().Be(Corte);
        pendencia.Prazo.Should().Be(Corte.AddHours(72));

        r.Fechou.Should().BeTrue();
        r.ResultadoSemana.Should().Be(-300m);
        r.SaldoAposCorte.Should().Be(0m);
        r.PendenciaCriada.Should().BeSameAs(pendencia);
        r.APagar.Should().Be(0m);
        r.NovoEstado.Should().Be(EstadoConta.Pendente);
    }

    [Fact] // caso 8
    public void Pagamento_em_48h_quita_a_pendencia_e_reativa_a_conta()
    {
        SemanaPerdedoraFechada();

        _fechamento.QuitarPendencia(_cliente, new Ator(Guid.NewGuid(), Perfis.Gerente), Corte.AddHours(48)).Sucesso.Should().BeTrue();

        Saldo().Should().Be(0m);
        Estado().Should().Be(EstadoConta.Ativa);
        Pendencias().Should().ContainSingle().Which.Status.Should().Be(StatusPendencia.Quitada);
    }

    [Fact] // caso 9
    public void Passadas_72h_sem_pagar_a_pendencia_vence_e_a_conta_e_bloqueada()
    {
        SemanaPerdedoraFechada();

        // Ainda dentro do prazo: nada muda.
        _fechamento.VencerPendencias(Corte.AddHours(71)).Should().Be(0);
        Estado().Should().Be(EstadoConta.Pendente);

        _fechamento.VencerPendencias(Corte.AddHours(73)).Should().Be(1);

        Saldo().Should().Be(0m);
        Estado().Should().Be(EstadoConta.Bloqueada);
        Pendencias().Should().ContainSingle().Which.Status.Should().Be(StatusPendencia.Vencida);
    }

    [Fact] // caso 10
    public void Semana_ganhadora_zera_o_saldo_e_a_casa_paga_o_resultado()
    {
        Liberar(500m, "credito:1");
        Apostar(100m, "aposta:A");
        Premiar(400m, "premio:A"); // lucro liquido de 300
        Saldo().Should().Be(800m);

        var r = Fechar(somaAbertos: 0m, resultado: 300m);

        Saldo().Should().Be(0m);
        Estado().Should().Be(EstadoConta.Ativa);
        Pendencias().Should().BeEmpty();
        r.ResultadoSemana.Should().Be(300m);
        r.APagar.Should().Be(300m);
        r.PendenciaCriada.Should().BeNull();
        r.NovoEstado.Should().Be(EstadoConta.Ativa);
    }

    [Fact] // caso 11
    public void Semana_zerada_expira_o_credito_sem_pendencia_e_sem_pagamento()
    {
        Liberar(500m, "credito:1");
        Apostar(300m, "aposta:A"); // 200 de credito ficam sem usar
        Premiar(300m, "premio:A"); // apostas e premios empatam: resultado 0

        var r = Fechar(somaAbertos: 0m, resultado: 0m);

        Saldo().Should().Be(0m);
        Estado().Should().Be(EstadoConta.Ativa);
        Pendencias().Should().BeEmpty();
        r.ResultadoSemana.Should().Be(0m);
        r.APagar.Should().Be(0m);
        r.PendenciaCriada.Should().BeNull();
    }

    // ---------- carry-forward: bilhete aberto atravessa o corte ----------

    [Fact] // exemplo A
    public void Semana_positiva_com_bilhete_aberto_paga_o_resultado_e_carrega_a_reserva()
    {
        Liberar(500m, "credito:1");
        Apostar(100m, "aposta:A");
        Premiar(200m, "premio:A"); // bilhete A ganhou: +100 de resultado
        Apostar(100m, "aposta:B"); // bilhete B segue aberto no corte
        Saldo().Should().Be(500m);

        var r = Fechar(somaAbertos: 100m, resultado: 100m);

        Saldo().Should().Be(-100m); // = -somaAbertos
        r.SaldoAposCorte.Should().Be(-100m);
        r.SomaAbertos.Should().Be(100m);
        r.APagar.Should().Be(100m);
        r.PendenciaCriada.Should().BeNull();
        Pendencias().Should().BeEmpty();
        Estado().Should().Be(EstadoConta.Ativa);
    }

    [Fact] // exemplo B
    public void Semana_negativa_com_bilhete_aberto_cria_pendencia_e_carrega_a_reserva()
    {
        Liberar(500m, "credito:1");
        Apostar(200m, "aposta:A"); // bilhete A perdeu: -200 de resultado
        Apostar(100m, "aposta:B"); // bilhete B segue aberto no corte
        Saldo().Should().Be(200m);

        var r = Fechar(somaAbertos: 100m, resultado: -200m);

        Saldo().Should().Be(-100m); // = -somaAbertos
        r.SaldoAposCorte.Should().Be(-100m);
        r.APagar.Should().Be(0m);
        Pendencias().Should().ContainSingle().Which.Valor.Should().Be(200m);
        Estado().Should().Be(EstadoConta.Pendente);
    }

    [Fact] // o bilhete carregado e liquidado na semana seguinte: o resultado entra nela
    public void Bilhete_carregado_que_ganha_na_semana_seguinte_fecha_com_saldo_zero()
    {
        Liberar(500m, "credito:1");
        Apostar(100m, "aposta:B");
        Fechar(somaAbertos: 100m, resultado: 0m);
        Saldo().Should().Be(-100m);

        _relogio.Agora = Corte.AddDays(2); // terca da semana seguinte
        Premiar(250m, "premio:B"); // B ganhou com odd 2.5: +150 de resultado
        var r = Fechar(somaAbertos: 0m, resultado: 150m, corte: Corte.AddDays(7));

        r.APagar.Should().Be(150m);
        Saldo().Should().Be(0m);
    }

    // ---------- fechamento atrasado: o resultado nao depende de quando roda ----------

    [Fact]
    public void Fechamento_atrasado_ignora_lancamentos_feitos_depois_do_corte()
    {
        Liberar(500m, "credito:1");
        Apostar(200m, "aposta:A"); // perdida
        Apostar(100m, "aposta:B"); // aberta no corte
        Saldo().Should().Be(200m);

        // Segunda-feira, ja na semana nova: credito novo e aposta nova, antes de o fechamento rodar.
        _relogio.Agora = Corte.AddDays(1);
        Liberar(300m, "credito:2");
        Apostar(50m, "aposta:C");
        Saldo().Should().Be(450m);

        var r = Fechar(somaAbertos: 100m, resultado: -200m);

        // A zeragem olha so o saldo do corte (200): -100 - 200 = -300, carimbada com o corte.
        var zeragem = _db.Lancamentos.Single(x => x.Tipo == LedgerType.ZeragemFechamento);
        zeragem.Valor.Should().Be(-300m);
        zeragem.CriadoEm.Should().Be(Corte);

        r.SaldoAposCorte.Should().Be(-100m);                // = -somaAbertos
        Saldo().Should().Be(-100m + 300m - 50m);            // saldo do corte + a semana nova, intacta
        Pendencias().Should().ContainSingle().Which.Valor.Should().Be(200m);
    }

    [Fact]
    public void Fechar_na_hora_ou_atrasado_da_a_mesma_zeragem()
    {
        Liberar(500m, "credito:1");
        Apostar(300m, "aposta:A");

        _relogio.Agora = Corte.AddDays(3);
        Liberar(1000m, "credito:2"); // so existe porque o fechamento atrasou

        Fechar(somaAbertos: 0m, resultado: -300m);

        _db.Lancamentos.Single(x => x.Tipo == LedgerType.ZeragemFechamento).Valor.Should().Be(-200m);
        Saldo().Should().Be(1000m);
    }

    // ---------- idempotencia pela marca FechamentoSemana ----------

    [Fact]
    public void Fechar_o_mesmo_corte_de_novo_nao_duplica_a_pendencia()
    {
        SemanaPerdedoraFechada();

        var r = Fechar(somaAbertos: 0m, resultado: -300m);

        r.Fechou.Should().BeFalse();
        r.PendenciaCriada.Should().BeNull();
        Saldo().Should().Be(0m);
        Pendencias().Should().ContainSingle();
        _db.Fechamentos.Should().ContainSingle();
    }

    [Fact]
    public void A_marca_guarda_o_que_foi_apurado()
    {
        Liberar(500m, "credito:1");
        Apostar(100m, "aposta:A");
        Premiar(200m, "premio:A");
        Apostar(100m, "aposta:B");

        Fechar(somaAbertos: 100m, resultado: 100m);

        var marca = _db.Fechamentos.Should().ContainSingle().Subject;
        marca.ClientId.Should().Be(_cliente.Value);
        marca.Corte.Should().Be(Corte);
        marca.Resultado.Should().Be(100m);
        marca.APagar.Should().Be(100m);
        marca.SomaAbertos.Should().Be(100m);
    }

    [Fact] // zeragem 0 e nada a gravar alem da marca: a segunda execucao nao pode pagar de novo
    public void Segunda_execucao_nao_repete_o_pagamento_mesmo_com_zeragem_zero()
    {
        // Sem lancamento nenhum: saldo 0 e somaAbertos 0, entao a zeragem e 0.
        var primeira = Fechar(somaAbertos: 0m, resultado: 100m);
        var segunda = Fechar(somaAbertos: 0m, resultado: 100m);

        primeira.Fechou.Should().BeTrue();
        primeira.APagar.Should().Be(100m);

        segunda.Fechou.Should().BeFalse();
        segunda.APagar.Should().Be(0m);
        segunda.ResultadoSemana.Should().Be(100m);

        _db.Lancamentos.Should().BeEmpty();
        _db.Fechamentos.Should().ContainSingle();
    }

    [Fact] // corte "agora" no endpoint de dev: dois cortes no mesmo dia, com zeragem nos dois
    public void Dois_cortes_no_mesmo_dia_gravam_duas_zeragens_sem_colidir_a_chave()
    {
        Liberar(500m, "credito:1");
        Fechar(somaAbertos: 0m, resultado: 0m);            // corte 1: zera os 500

        _relogio.Agora = Corte.AddMinutes(10);
        Liberar(200m, "credito:2");                         // entre o corte 1 e o corte 2
        var segundo = _fechamento.FecharSemana(_cliente, Corte, Corte.AddMinutes(30)); // corte 2, mesmo dia

        segundo.Fechou.Should().BeTrue();
        var zeragens = _db.Lancamentos.Where(x => x.Tipo == LedgerType.ZeragemFechamento).ToList();
        zeragens.Should().HaveCount(2);
        zeragens.Select(z => z.IdempotencyKey).Should().OnlyHaveUniqueItems();
        Saldo().Should().Be(0m);
    }

    [Fact]
    public void UltimoCorteFechado_devolve_o_corte_mais_recente_do_cliente()
    {
        _fechamento.UltimoCorteFechado(_cliente).Should().BeNull();

        Fechar(somaAbertos: 0m, resultado: 0m, corte: Corte);
        Fechar(somaAbertos: 0m, resultado: 0m, corte: Corte.AddDays(7));
        Fechar(somaAbertos: 0m, resultado: 0m, corte: Corte.AddDays(-7));

        _fechamento.UltimoCorteFechado(_cliente).Should().Be(Corte.AddDays(7));
        _fechamento.UltimoCorteFechado(new ClientId(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public void Cortes_diferentes_do_mesmo_cliente_fecham_separadamente()
    {
        Fechar(somaAbertos: 0m, resultado: 100m);
        var r = Fechar(somaAbertos: 0m, resultado: 50m, corte: Corte.AddDays(7));

        r.Fechou.Should().BeTrue();
        r.APagar.Should().Be(50m);
        _db.Fechamentos.Should().HaveCount(2);
    }

    [Fact] // perdeu todo o credito: saldo ja e 0, nao ha lancamento de zeragem para marcar o corte
    public void Fechar_de_novo_sem_zeragem_tambem_nao_duplica_a_pendencia()
    {
        Liberar(500m, "credito:1");
        Apostar(500m, "aposta:A"); // perdida
        Fechar(somaAbertos: 0m, resultado: -500m).Fechou.Should().BeTrue();

        var r = Fechar(somaAbertos: 0m, resultado: -500m);

        r.Fechou.Should().BeFalse();
        Pendencias().Should().ContainSingle();
    }
}
