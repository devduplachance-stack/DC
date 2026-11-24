using DuplaChance.Carteira;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Bloqueio e desbloqueio manual pelo gerente, com o log append-only, e o efeito na aceitacao.
public sealed class BloqueioTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 11, 24, 15, 0, 0, TimeSpan.Zero);

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly BloqueioService _bloqueios;
    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Ator _gerente = new(Guid.NewGuid(), Perfis.Gerente);
    private readonly AuditoriaFalsa _auditoria = new();

    public BloqueioTests() => _bloqueios = new BloqueioService(_bancoCarteira.Db, _auditoria);

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    private EstadoConta Estado() => _bloqueios.Situacao(_cliente).Estado;

    private void CriarConta(EstadoConta estado)
    {
        var conta = new Conta(_cliente, Agora.AddDays(-10));
        if (estado == EstadoConta.Pendente) conta.MarcarPendente();
        if (estado == EstadoConta.Bloqueada) conta.Bloquear();
        _bancoCarteira.Db.Contas.Add(conta);
        _bancoCarteira.Db.SaveChanges();
    }

    // --- bloquear ---

    [Fact]
    public void Bloquear_conta_ativa_leva_a_Bloqueada_e_registra_motivo_quem_e_quando()
    {
        // Sem registro de conta = Ativa (a conta passa a existir).
        var r = _bloqueios.Bloquear(_cliente, "  suspeita de fraude  ", _gerente, Agora);

        r.Sucesso.Should().BeTrue();
        r.Estado.Should().Be(EstadoConta.Bloqueada);
        Estado().Should().Be(EstadoConta.Bloqueada);

        var registro = _bloqueios.Historico(_cliente).Should().ContainSingle().Subject;
        registro.Acao.Should().Be(AcaoBloqueio.Bloqueio);
        registro.Motivo.Should().Be("suspeita de fraude");
        registro.UsuarioId.Should().Be(_gerente.UsuarioId);
        registro.Em.Should().Be(Agora);
        registro.EstadoAnterior.Should().Be(EstadoConta.Ativa);

        _bloqueios.Situacao(_cliente).UltimoBloqueio.Should().BeEquivalentTo(registro);
        _bloqueios.Situacao(_cliente).PodeApostar.Should().BeFalse();
    }

    [Fact]
    public void Bloquear_conta_pendente_tambem_vale()
    {
        CriarConta(EstadoConta.Pendente);

        var r = _bloqueios.Bloquear(_cliente, "nao pagou", _gerente, Agora);

        r.Estado.Should().Be(EstadoConta.Bloqueada);
        _bloqueios.Historico(_cliente).Single().EstadoAnterior.Should().Be(EstadoConta.Pendente);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Bloquear_sem_motivo_e_recusado_sem_mudar_nada(string? motivo)
    {
        var r = _bloqueios.Bloquear(_cliente, motivo, _gerente, Agora);

        r.Sucesso.Should().BeFalse();
        r.Recusa.Should().Be(MotivoRecusaBloqueio.MotivoObrigatorio);
        r.Mensagem.Should().Be("informe o motivo do bloqueio");
        Estado().Should().Be(EstadoConta.Ativa);
        _bloqueios.Historico(_cliente).Should().BeEmpty();
    }

    [Fact]
    public void Bloquear_conta_ja_bloqueada_e_transicao_invalida_com_erro_claro()
    {
        _bloqueios.Bloquear(_cliente, "primeiro", _gerente, Agora);

        var r = _bloqueios.Bloquear(_cliente, "de novo", _gerente, Agora.AddHours(1));

        r.Recusa.Should().Be(MotivoRecusaBloqueio.TransicaoInvalida);
        r.Mensagem.Should().Be("a conta já está bloqueada");
        r.Estado.Should().Be(EstadoConta.Bloqueada);
        _bloqueios.Historico(_cliente).Should().HaveCount(1);
    }

    // --- desbloquear ---

    [Fact]
    public void Desbloquear_conta_bloqueada_volta_a_Ativa_e_registra()
    {
        _bloqueios.Bloquear(_cliente, "conferencia", _gerente, Agora);
        var outroGerente = new Ator(Guid.NewGuid(), Perfis.Admin);

        var r = _bloqueios.Desbloquear(_cliente, null, outroGerente, Agora.AddHours(2));

        r.Sucesso.Should().BeTrue();
        r.Estado.Should().Be(EstadoConta.Ativa);
        Estado().Should().Be(EstadoConta.Ativa);
        _bloqueios.Situacao(_cliente).UltimoBloqueio.Should().BeNull();

        var historico = _bloqueios.Historico(_cliente);
        historico.Select(h => h.Acao).Should().Equal(AcaoBloqueio.Bloqueio, AcaoBloqueio.Desbloqueio);
        historico[1].UsuarioId.Should().Be(outroGerente.UsuarioId);
        historico[1].Em.Should().Be(Agora.AddHours(2));
        historico[1].EstadoAnterior.Should().Be(EstadoConta.Bloqueada);
        historico[1].Motivo.Should().BeNull();
    }

    [Fact]
    public void Desbloquear_tambem_vale_para_bloqueio_por_pendencia_vencida()
    {
        CriarConta(EstadoConta.Bloqueada); // bloqueada pelo vencimento, sem registro manual

        _bloqueios.Desbloquear(_cliente, "acerto recebido", _gerente, Agora).Estado.Should().Be(EstadoConta.Ativa);
    }

    [Theory]
    [InlineData(EstadoConta.Ativa)]
    [InlineData(EstadoConta.Pendente)]
    public void Desbloquear_conta_que_nao_esta_bloqueada_e_transicao_invalida_com_erro_claro(EstadoConta estado)
    {
        CriarConta(estado);

        var r = _bloqueios.Desbloquear(_cliente, null, _gerente, Agora);

        r.Recusa.Should().Be(MotivoRecusaBloqueio.TransicaoInvalida);
        r.Mensagem.Should().Be($"a conta não está bloqueada (estado atual: {estado})");
        Estado().Should().Be(estado);
        _bloqueios.Historico(_cliente).Should().BeEmpty();
    }

    [Fact]
    public void Desbloquear_cliente_sem_conta_e_transicao_invalida()
    {
        _bloqueios.Desbloquear(_cliente, null, _gerente, Agora).Recusa.Should().Be(MotivoRecusaBloqueio.TransicaoInvalida);
    }

    // --- efeito na aceitacao ---

    [Fact]
    public void Cliente_bloqueado_e_recusado_na_aposta_e_volta_a_apostar_depois_do_desbloqueio()
    {
        var feed = new FeedFalso();
        feed.Definir("sel-0", 2.0m);
        var carteira = new WalletService(_bancoCarteira.Db);
        var aceitacao = new BetAcceptanceService(
            _bancoBilhetes.Db, new ContaConsulta(_bancoCarteira.Db), feed,
            new RiskEvaluator(Options.Create(new ParametrosRisco())), carteira, TimeProvider.System);
        var cliente = new ClientId(_cliente);
        carteira.LiberarCredito(cliente, new Money(500m), "credito:1");

        BetSlipInput Pedido(string requestId) => new(
            cliente, BetType.Simples,
            new List<BetSelectionInput> { new(new FixtureId("jogo-0"), new MarketId("mkt-0"), new SelectionId("sel-0"), 2.0m, 1) },
            new Money(100m), requestId);

        _bloqueios.Bloquear(_cliente, "teste", _gerente, Agora);
        var recusada = aceitacao.Apostar(Pedido("req-1"));

        recusada.Status.Should().Be(PlacementStatus.Recusada);
        recusada.Motivo.Should().Be("conta bloqueada");
        carteira.SaldoDisponivel(cliente).Amount.Should().Be(500m);

        _bloqueios.Desbloquear(_cliente, null, _gerente, Agora.AddMinutes(5));
        var aceita = aceitacao.Apostar(Pedido("req-2"));

        aceita.Status.Should().Be(PlacementStatus.Aceita);
        carteira.SaldoDisponivel(cliente).Amount.Should().Be(400m);
    }
}
