using DuplaChance.Auditoria;
using DuplaChance.Carteira;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// Gerente quita a pendencia (Pix recebido): Pendente -> Ativa, pendencia Quitada, evento
// PendenciaQuitada na auditoria. Conta Ativa, Bloqueada ou sem pendencia: recusa clara.
public sealed class QuitacaoPendenciaTests : IDisposable
{
    private static readonly DateTimeOffset Corte = new(2026, 11, 22, 23, 59, 0, TimeSpan.FromHours(-3));
    private static readonly DateTimeOffset Pagamento = Corte.AddHours(30);
    private static readonly DateTimeOffset Real = Corte.AddHours(31);

    private sealed class BilhetesFalsos : IBilheteConsulta
    {
        public decimal Resultado { get; set; }
        public Money SomaStakesAbertos(ClientId cliente, DateTimeOffset corte) => Money.Zero;
        public Money ResultadoLiquidado(ClientId cliente, DateTimeOffset inicio, DateTimeOffset corte) => new(Resultado);
    }

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly AuditoriaDbTeste _bancoAuditoria = new();
    private readonly BilhetesFalsos _bilhetes = new();
    private readonly FechamentoService _fechamento;
    private readonly ClientId _cliente = new(Guid.NewGuid());
    private readonly Ator _gerente = new(Guid.NewGuid(), Perfis.Gerente, "gerente@duplachance.dev");

    public QuitacaoPendenciaTests()
        => _fechamento = new FechamentoService(_bancoCarteira.Db, _bilhetes, new AuditoriaService(_bancoAuditoria.Db));

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoAuditoria.Dispose();
    }

    private Pendencia FecharComPrejuizo(decimal valor)
    {
        _bilhetes.Resultado = -valor;
        return _fechamento.FecharSemana(_cliente, Corte.AddDays(-7), Corte).PendenciaCriada!;
    }

    private EstadoConta Estado() => _bancoCarteira.Db.Contas.Find(_cliente.Value)?.Estado ?? EstadoConta.Ativa;
    private List<Pendencia> Pendencias() => _bancoCarteira.Db.Pendencias.Where(p => p.ClientId == _cliente.Value).ToList();

    private List<RegistroAuditoria> Eventos(AcaoAuditoria acao)
        => new AuditoriaService(_bancoAuditoria.NovoContexto()).Consultar(new FiltroAuditoria(Acao: acao)).ToList();

    [Fact]
    public void Quitar_leva_a_conta_Pendente_de_volta_a_Ativa_e_marca_a_pendencia_Quitada()
    {
        FecharComPrejuizo(40m);
        Estado().Should().Be(EstadoConta.Pendente);

        var r = _fechamento.QuitarPendencia(_cliente, _gerente, Pagamento, auditadoEm: Real);

        r.Sucesso.Should().BeTrue();
        r.Estado.Should().Be(EstadoConta.Ativa);
        r.ValorQuitado.Should().Be(40m);
        r.PendenciasQuitadas.Should().Be(1);
        Estado().Should().Be(EstadoConta.Ativa);
        Pendencias().Should().ContainSingle().Which.Status.Should().Be(StatusPendencia.Quitada);
    }

    [Fact]
    public void Quitacao_grava_evento_com_o_ator_gerente_e_o_valor()
    {
        FecharComPrejuizo(40m);

        _fechamento.QuitarPendencia(_cliente, _gerente, Pagamento, auditadoEm: Real);

        var e = Eventos(AcaoAuditoria.PendenciaQuitada).Should().ContainSingle().Subject;
        e.AtorUsuarioId.Should().Be(_gerente.UsuarioId);
        e.AtorPerfil.Should().Be("Gerente");
        e.AtorEmail.Should().Be("gerente@duplachance.dev");
        e.ClienteId.Should().Be(_cliente.Value);
        e.Em.Should().Be(Real.ToUniversalTime()); // quando o gerente agiu
        var d = e.LerDetalhes();
        d["valor"].Should().Be("40.00");
        d["pendencias"].Should().Be("1");
        DateTimeOffset.Parse(d["quitadaEm"]!).Should().Be(Pagamento); // o instante do pagamento
        d["estadoAnterior"].Should().Be("Pendente");
    }

    [Fact]
    public void Sem_pendencia_aberta_da_erro_claro_e_nao_audita()
    {
        var r = _fechamento.QuitarPendencia(_cliente, _gerente, Pagamento);

        r.Sucesso.Should().BeFalse();
        r.Erro.Should().Be("o cliente não tem pendência aberta (conta Ativa)");
        Eventos(AcaoAuditoria.PendenciaQuitada).Should().BeEmpty();
    }

    [Fact]
    public void Conta_Ativa_com_pendencia_aberta_da_erro()
    {
        // Pendente -> bloqueio manual -> desbloqueio: conta Ativa, mas a pendencia segue Aberta.
        FecharComPrejuizo(40m);
        var bloqueios = new BloqueioService(_bancoCarteira.Db, new AuditoriaFalsa());
        bloqueios.Bloquear(_cliente.Value, "conferencia", _gerente, Corte.AddHours(1));
        bloqueios.Desbloquear(_cliente.Value, null, _gerente, Corte.AddHours(2));

        var r = _fechamento.QuitarPendencia(_cliente, _gerente, Pagamento);

        r.Sucesso.Should().BeFalse();
        r.Erro.Should().Be("a conta não está Pendente (estado atual: Ativa): não há o que regularizar por aqui");
        Pendencias().Single().Status.Should().Be(StatusPendencia.Aberta);
    }

    [Fact]
    public void Conta_Bloqueada_por_pendencia_vencida_nao_e_quitada_por_aqui()
    {
        var pendencia = FecharComPrejuizo(40m);
        _fechamento.VencerPendencias(pendencia.Prazo.AddHours(1));
        Estado().Should().Be(EstadoConta.Bloqueada);

        var r = _fechamento.QuitarPendencia(_cliente, _gerente, pendencia.Prazo.AddHours(2));

        r.Sucesso.Should().BeFalse();
        r.Estado.Should().Be(EstadoConta.Bloqueada);
        r.Erro.Should().Contain("bloqueada").And.Contain("desbloqueio manual");
        Estado().Should().Be(EstadoConta.Bloqueada);
        Pendencias().Single().Status.Should().Be(StatusPendencia.Vencida);
        Eventos(AcaoAuditoria.PendenciaQuitada).Should().BeEmpty();
    }

    [Fact]
    public void Prazo_estourado_antes_do_job_vencer_tambem_e_recusado()
    {
        var pendencia = FecharComPrejuizo(40m);

        var r = _fechamento.QuitarPendencia(_cliente, _gerente, pendencia.Prazo.AddMinutes(1));

        r.Sucesso.Should().BeFalse();
        r.Erro.Should().StartWith("o prazo de 72h da pendência já passou").And.Contain("desbloqueio manual");
        Estado().Should().Be(EstadoConta.Pendente);
        Pendencias().Single().Status.Should().Be(StatusPendencia.Aberta);
    }

    [Fact]
    public void Quitar_de_novo_da_erro_e_nao_duplica_o_evento()
    {
        FecharComPrejuizo(40m);
        _fechamento.QuitarPendencia(_cliente, _gerente, Pagamento).Sucesso.Should().BeTrue();

        _fechamento.QuitarPendencia(_cliente, _gerente, Pagamento).Sucesso.Should().BeFalse();

        Eventos(AcaoAuditoria.PendenciaQuitada).Should().ContainSingle();
    }

    [Fact]
    public void PendenciaQuitada_entra_no_filtro_da_auditoria()
    {
        Enum.TryParse<AcaoAuditoria>("PendenciaQuitada", ignoreCase: true, out var acao).Should().BeTrue();
        Enum.IsDefined(acao).Should().BeTrue();
        acao.Should().Be(AcaoAuditoria.PendenciaQuitada);
    }
}
