using DuplaChance.Auditoria;
using DuplaChance.Carteira;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Trilha de auditoria: cada acao de gestao grava o evento certo (servicos reais + AuditoriaService
// sobre SQLite); a consulta ordena e filtra; o log e so-insercao.
public sealed class AuditoriaTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 11, 24, 15, 0, 0, TimeSpan.Zero);

    private readonly AuditoriaDbTeste _bancoAuditoria = new();
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly AuditoriaService _auditoria;
    private readonly WalletService _carteira;
    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Ator _gerente = new(Guid.NewGuid(), Perfis.Gerente);
    private readonly Ator _admin = new(Guid.NewGuid(), Perfis.Admin);

    public AuditoriaTests()
    {
        _auditoria = new AuditoriaService(_bancoAuditoria.Db);
        _carteira = new WalletService(_bancoCarteira.Db);
    }

    public void Dispose()
    {
        _bancoAuditoria.Dispose();
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    private List<RegistroAuditoria> Trilha(FiltroAuditoria? filtro = null)
        => new AuditoriaService(_bancoAuditoria.NovoContexto()).Consultar(filtro ?? new FiltroAuditoria()).ToList();

    // --- cada acao grava um evento ---

    [Fact]
    public void Credito_liberado_grava_evento_com_ator_valor_e_cliente()
    {
        var creditos = new CreditoService(_carteira, _auditoria);

        creditos.Liberar(_cliente, 250m, "lib-1", _gerente, Agora).Should().BeTrue();

        var e = Trilha().Should().ContainSingle().Subject;
        e.Acao.Should().Be(AcaoAuditoria.CreditoLiberado);
        e.AtorUsuarioId.Should().Be(_gerente.UsuarioId);
        e.AtorPerfil.Should().Be("Gerente");
        e.ClienteId.Should().Be(_cliente);
        e.BilheteId.Should().BeNull();
        e.Em.Should().Be(Agora);
        e.LerDetalhes().Should().Equal(new Dictionary<string, string?> { ["valor"] = "250.00", ["idLiberacao"] = "lib-1" });
    }

    [Fact]
    public void Credito_reenviado_com_a_mesma_liberacao_nao_credita_nem_audita_de_novo()
    {
        var creditos = new CreditoService(_carteira, _auditoria);
        creditos.Liberar(_cliente, 100m, "lib-1", _gerente, Agora);

        creditos.Liberar(_cliente, 100m, "lib-1", _gerente, Agora.AddSeconds(5)).Should().BeFalse();

        Trilha().Should().HaveCount(1);
        _carteira.SaldoDisponivel(new ClientId(_cliente)).Amount.Should().Be(100m);
    }

    [Theory]
    [InlineData(true, "Ganho", "92.50", "Won")]
    [InlineData(false, "Perdido", "0.00", "Lost")]
    public void Bilhete_liquidado_grava_evento_com_resultado_e_premio(bool ganhou, string status, string premio, string resultado)
    {
        var bilheteId = ApostarSimples(50m, odd: 1.85m);
        var liquidacao = new LiquidacaoService(_bancoBilhetes.Db, _carteira, _auditoria);
        var retroativo = Agora.AddHours(-3);

        liquidacao.LiquidarBilhete(
            bilheteId,
            new Dictionary<SelectionId, SettlementResult> { [new SelectionId("sel-0")] = ganhou ? SettlementResult.Won : SettlementResult.Lost },
            retroativo, _admin, auditadoEm: Agora);

        var e = Trilha().Should().ContainSingle().Subject;
        e.Acao.Should().Be(AcaoAuditoria.BilheteLiquidado);
        e.AtorUsuarioId.Should().Be(_admin.UsuarioId);
        e.AtorPerfil.Should().Be("Admin");
        e.ClienteId.Should().Be(_cliente);
        e.BilheteId.Should().Be(bilheteId);
        e.Em.Should().Be(Agora); // quando o gerente agiu, nao o instante retroativo da liquidacao
        var d = e.LerDetalhes();
        d["resultado"].Should().Be(status);
        d["premioCreditado"].Should().Be(premio);
        d["selecoes"].Should().Be($"sel-0={resultado}");
        DateTimeOffset.Parse(d["liquidadoEm"]!).Should().Be(retroativo);
    }

    [Fact]
    public void Liquidar_bilhete_ja_liquidado_nao_audita_de_novo()
    {
        var bilheteId = ApostarSimples(50m, odd: 1.85m);
        var liquidacao = new LiquidacaoService(_bancoBilhetes.Db, _carteira, _auditoria);
        var lost = new Dictionary<SelectionId, SettlementResult> { [new SelectionId("sel-0")] = SettlementResult.Lost };
        liquidacao.LiquidarBilhete(bilheteId, lost, Agora, _gerente);

        liquidacao.LiquidarBilhete(bilheteId, lost, Agora.AddMinutes(1), _gerente).Liquidou.Should().BeFalse();

        Trilha().Should().HaveCount(1);
    }

    [Fact]
    public void Liquidacao_sem_ator_nao_audita()
    {
        var bilheteId = ApostarSimples(50m, odd: 1.85m);

        new LiquidacaoService(_bancoBilhetes.Db, _carteira, _auditoria).LiquidarBilhete(
            bilheteId, new Dictionary<SelectionId, SettlementResult> { [new SelectionId("sel-0")] = SettlementResult.Lost }, Agora);

        Trilha().Should().BeEmpty();
    }

    [Fact]
    public void Bloqueio_e_desbloqueio_gravam_eventos_com_ator_motivo_e_estado_anterior()
    {
        var bloqueios = new BloqueioService(_bancoCarteira.Db, _auditoria);

        bloqueios.Bloquear(_cliente, "conferencia de documentos", _gerente, Agora);
        bloqueios.Desbloquear(_cliente, "documentos ok", _admin, Agora.AddHours(1));

        var trilha = Trilha(); // mais recente primeiro
        trilha.Select(e => e.Acao).Should().Equal(AcaoAuditoria.ContaDesbloqueada, AcaoAuditoria.ContaBloqueada);

        var bloqueio = trilha[1];
        bloqueio.AtorUsuarioId.Should().Be(_gerente.UsuarioId);
        bloqueio.ClienteId.Should().Be(_cliente);
        bloqueio.Em.Should().Be(Agora);
        bloqueio.LerDetalhes().Should().Equal(new Dictionary<string, string?> { ["motivo"] = "conferencia de documentos", ["estadoAnterior"] = "Ativa" });

        var desbloqueio = trilha[0];
        desbloqueio.AtorUsuarioId.Should().Be(_admin.UsuarioId);
        desbloqueio.AtorPerfil.Should().Be("Admin");
        desbloqueio.LerDetalhes().Should().Equal(new Dictionary<string, string?> { ["motivo"] = "documentos ok", ["estadoAnterior"] = "Bloqueada" });

        // O registro_bloqueio segue com o seu papel: o detalhe atomico da conta.
        bloqueios.Historico(_cliente).Should().HaveCount(2);
    }

    [Fact]
    public void Acao_recusada_nao_gera_evento()
    {
        var bloqueios = new BloqueioService(_bancoCarteira.Db, _auditoria);

        bloqueios.Bloquear(_cliente, "", _gerente, Agora).Sucesso.Should().BeFalse();
        bloqueios.Desbloquear(_cliente, null, _gerente, Agora).Sucesso.Should().BeFalse();

        Trilha().Should().BeEmpty();
    }

    [Fact]
    public void Falha_ao_gravar_a_auditoria_nao_desfaz_nem_derruba_a_acao()
    {
        var auditoriaFora = new AuditoriaFalsa { Falhar = true };
        var bloqueios = new BloqueioService(_bancoCarteira.Db, auditoriaFora);

        var r = bloqueios.Bloquear(_cliente, "teste", _gerente, Agora);

        r.Sucesso.Should().BeTrue();
        bloqueios.Situacao(_cliente).Estado.Should().Be(EstadoConta.Bloqueada);
    }

    // --- consulta ---

    private void Evento(AcaoAuditoria acao, Guid cliente, DateTimeOffset em)
        => _auditoria.Registrar(new EventoAuditoria(acao, _gerente, cliente, null, new Dictionary<string, string?>(), em));

    [Fact]
    public void Consulta_ordena_do_mais_recente_ao_mais_antigo()
    {
        var outro = Guid.NewGuid();
        Evento(AcaoAuditoria.CreditoLiberado, _cliente, Agora.AddHours(-2));
        Evento(AcaoAuditoria.ContaBloqueada, outro, Agora);
        Evento(AcaoAuditoria.CreditoLiberado, outro, Agora.AddHours(-1));
        // Mesmo instante do anterior em outro fuso: a ordem e pelo instante, nao pelo texto.
        Evento(AcaoAuditoria.ContaDesbloqueada, _cliente, Agora.AddHours(1).ToOffset(TimeSpan.FromHours(-3)));

        Trilha().Select(e => e.Acao).Should().Equal(
            AcaoAuditoria.ContaDesbloqueada, AcaoAuditoria.ContaBloqueada, AcaoAuditoria.CreditoLiberado, AcaoAuditoria.CreditoLiberado);
        Trilha().Select(e => e.Em).Should().BeInDescendingOrder();
    }

    [Fact]
    public void Empate_no_instante_mostra_o_inserido_por_ultimo_primeiro()
    {
        Evento(AcaoAuditoria.ContaBloqueada, _cliente, Agora);
        Evento(AcaoAuditoria.ContaDesbloqueada, _cliente, Agora);

        Trilha().Select(e => e.Acao).Should().Equal(AcaoAuditoria.ContaDesbloqueada, AcaoAuditoria.ContaBloqueada);
    }

    [Fact]
    public void Consulta_filtra_por_cliente_acao_e_periodo()
    {
        var outro = Guid.NewGuid();
        Evento(AcaoAuditoria.CreditoLiberado, _cliente, Agora.AddDays(-2));
        Evento(AcaoAuditoria.CreditoLiberado, _cliente, Agora.AddDays(-1));
        Evento(AcaoAuditoria.ContaBloqueada, _cliente, Agora);
        Evento(AcaoAuditoria.CreditoLiberado, outro, Agora.AddDays(-1));

        Trilha(new FiltroAuditoria(ClienteId: _cliente)).Should().HaveCount(3).And.OnlyContain(e => e.ClienteId == _cliente);
        Trilha(new FiltroAuditoria(Acao: AcaoAuditoria.CreditoLiberado)).Should().HaveCount(3);
        Trilha(new FiltroAuditoria(ClienteId: _cliente, Acao: AcaoAuditoria.CreditoLiberado)).Should().HaveCount(2);

        // Periodo inclusivo nas duas pontas, e as pontas podem vir em outro fuso.
        var periodo = Trilha(new FiltroAuditoria(De: Agora.AddDays(-1), Ate: Agora.ToOffset(TimeSpan.FromHours(-3))));
        periodo.Should().HaveCount(3).And.OnlyContain(e => e.Em >= Agora.AddDays(-1));
        Trilha(new FiltroAuditoria(Ate: Agora.AddDays(-2))).Should().ContainSingle();
    }

    [Fact]
    public void Consulta_respeita_o_limite()
    {
        for (var i = 0; i < 5; i++)
            Evento(AcaoAuditoria.CreditoLiberado, _cliente, Agora.AddMinutes(i));

        var ultimos = Trilha(new FiltroAuditoria(Limite: 2));
        ultimos.Should().HaveCount(2);
        ultimos[0].Em.Should().Be(Agora.AddMinutes(4));
    }

    // --- so-insercao ---

    [Fact]
    public void Log_e_so_insercao_alterar_ou_apagar_e_recusado()
    {
        Evento(AcaoAuditoria.CreditoLiberado, _cliente, Agora);

        using (var db = _bancoAuditoria.NovoContexto())
        {
            var registro = db.Registros.Single();
            db.Entry(registro).Property(r => r.AtorPerfil).CurrentValue = "Admin";
            db.Invoking(d => d.SaveChanges()).Should().Throw<InvalidOperationException>().WithMessage("*só-inserção*");
        }
        using (var db = _bancoAuditoria.NovoContexto())
        {
            db.Registros.Remove(db.Registros.Single());
            db.Invoking(d => d.SaveChanges()).Should().Throw<InvalidOperationException>().WithMessage("*só-inserção*");
        }

        Trilha().Single().AtorPerfil.Should().Be("Gerente");
    }

    [Fact]
    public void Registro_nao_tem_setters_publicos()
    {
        typeof(RegistroAuditoria).GetProperties()
            .Where(p => p.SetMethod is { IsPublic: true })
            .Should().BeEmpty();
    }

    // --- apoio ---

    /// <summary>Aposta simples aceita de verdade (aceitacao real), para ter um bilhete Aberto.</summary>
    private Guid ApostarSimples(decimal valor, decimal odd)
    {
        var feed = new FeedFalso();
        feed.Definir("sel-0", odd);
        var cliente = new ClientId(_cliente);
        _carteira.LiberarCredito(cliente, new Money(500m), $"credito:{Guid.NewGuid()}");
        var r = new BetAcceptanceService(
                _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), feed,
                new RiskEvaluator(Options.Create(new ParametrosRisco())), _carteira, TimeProvider.System)
            .Apostar(new BetSlipInput(
                cliente, BetType.Simples,
                new List<BetSelectionInput> { new(new FixtureId("jogo-0"), new MarketId("mkt-0"), new SelectionId("sel-0"), odd, 1) },
                new Money(valor), $"req-{Guid.NewGuid()}"));
        r.Status.Should().Be(PlacementStatus.Aceita);
        return r.BetId!.Value.Value;
    }
}
