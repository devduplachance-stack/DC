using DuplaChance.Auditoria;
using DuplaChance.Carteira;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// Eventos automaticos na auditoria, com o ator Sistema: fechamento semanal e bloqueio por
// pendencia vencida. FechamentoService real + AuditoriaService real, ambos sobre SQLite.
public sealed class AuditoriaAutomaticaTests : IDisposable
{
    private static readonly DateTimeOffset Corte = new(2026, 11, 22, 23, 59, 0, TimeSpan.FromHours(-3));
    private static readonly DateTimeOffset Inicio = Corte.AddDays(-7);
    private static readonly DateTimeOffset RodouEm = Corte.AddMinutes(1);

    private sealed class BilhetesFalsos : IBilheteConsulta
    {
        public decimal SomaAbertos { get; set; }
        public decimal Resultado { get; set; }
        public Money SomaStakesAbertos(ClientId cliente, DateTimeOffset corte) => new(SomaAbertos);
        public Money ResultadoLiquidado(ClientId cliente, DateTimeOffset inicio, DateTimeOffset corte) => new(Resultado);
    }

    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly AuditoriaDbTeste _bancoAuditoria = new();
    private readonly BilhetesFalsos _bilhetes = new();
    private readonly FechamentoService _fechamento;
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public AuditoriaAutomaticaTests()
        => _fechamento = new FechamentoService(_bancoCarteira.Db, _bilhetes, new AuditoriaService(_bancoAuditoria.Db));

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoAuditoria.Dispose();
    }

    private List<RegistroAuditoria> Trilha(FiltroAuditoria? filtro = null)
        => new AuditoriaService(_bancoAuditoria.NovoContexto()).Consultar(filtro ?? new FiltroAuditoria()).ToList();

    private FechamentoResultado Fechar(decimal resultado, decimal somaAbertos = 0m)
    {
        _bilhetes.Resultado = resultado;
        _bilhetes.SomaAbertos = somaAbertos;
        return _fechamento.FecharSemana(_cliente, Inicio, Corte, auditadoEm: RodouEm);
    }

    private static void DeveSerSistema(RegistroAuditoria e)
    {
        e.AtorUsuarioId.Should().Be(Ator.Sistema.UsuarioId);
        e.AtorPerfil.Should().Be("Sistema");
        e.AtorEmail.Should().Be("sistema@duplachance");
    }

    // --- ator Sistema ---

    [Fact]
    public void Ator_Sistema_tem_id_perfil_e_email_fixos()
    {
        Ator.Sistema.Should().Be(new Ator(Guid.Parse("5157e3a0-0000-4000-8000-000000000001"), "Sistema", "sistema@duplachance"));
        Ator.Sistema.EhSistema.Should().BeTrue();
        new Ator(Guid.NewGuid(), Perfis.Gerente).EhSistema.Should().BeFalse();
    }

    // --- fechamento semanal ---

    [Fact]
    public void Fechamento_com_prejuizo_gera_evento_Sistema_com_pendencia_e_estado_final()
    {
        var r = Fechar(resultado: -80m, somaAbertos: 30m);

        var e = Trilha().Should().ContainSingle().Subject;
        e.Acao.Should().Be(AcaoAuditoria.FechamentoSemana);
        DeveSerSistema(e);
        e.ClienteId.Should().Be(_cliente.Value);
        e.BilheteId.Should().BeNull();
        e.Em.Should().Be(RodouEm.ToUniversalTime());

        var d = e.LerDetalhes();
        d["resultado"].Should().Be("-80.00");
        d["aPagar"].Should().Be("0.00");
        d["somaAbertos"].Should().Be("30.00");
        d["pendencia"].Should().Be("80.00");
        DateTimeOffset.Parse(d["prazoPendencia"]!).Should().Be(r.PendenciaCriada!.Prazo);
        d["estadoFinal"].Should().Be("Pendente");
        DateTimeOffset.Parse(d["corte"]!).Should().Be(Corte);
        DateTimeOffset.Parse(d["inicioSemana"]!).Should().Be(Inicio);
    }

    [Fact]
    public void Fechamento_com_lucro_gera_evento_com_aPagar_e_sem_pendencia()
    {
        Fechar(resultado: 120m);

        var d = Trilha().Single().LerDetalhes();
        d["resultado"].Should().Be("120.00");
        d["aPagar"].Should().Be("120.00");
        d["estadoFinal"].Should().Be("Ativa");
        d.Should().NotContainKey("pendencia").And.NotContainKey("prazoPendencia");
    }

    [Fact]
    public void Fechar_o_mesmo_corte_de_novo_nao_audita_de_novo()
    {
        Fechar(resultado: 10m);

        Fechar(resultado: 10m).Fechou.Should().BeFalse();

        Trilha().Should().ContainSingle();
    }

    [Fact]
    public void Sem_auditadoEm_o_evento_fica_no_instante_do_corte()
    {
        _bilhetes.Resultado = 0m;
        _fechamento.FecharSemana(_cliente, Inicio, Corte);

        Trilha().Single().Em.Should().Be(Corte.ToUniversalTime());
    }

    // --- bloqueio por pendencia vencida ---

    [Fact]
    public void Pendencia_vencida_bloqueia_com_evento_Sistema_e_motivo()
    {
        var pendencia = Fechar(resultado: -50m).PendenciaCriada!;
        var vencimento = pendencia.Prazo.AddHours(1);

        _fechamento.VencerPendencias(vencimento).Should().Be(1);

        var e = Trilha(new FiltroAuditoria(Acao: AcaoAuditoria.ContaBloqueada)).Should().ContainSingle().Subject;
        DeveSerSistema(e);
        e.ClienteId.Should().Be(_cliente.Value);
        e.Em.Should().Be(vencimento.ToUniversalTime());
        var d = e.LerDetalhes();
        d["motivo"].Should().Be("pendência vencida");
        d["estadoAnterior"].Should().Be("Pendente");
        d["pendencia"].Should().Be("50.00");

        // O detalhe da conta (registro_bloqueio, na mesma transacao) tambem mostra o bloqueio automatico.
        var situacao = new BloqueioService(_bancoCarteira.Db, new AuditoriaFalsa()).Situacao(_cliente.Value);
        situacao.Estado.Should().Be(EstadoConta.Bloqueada);
        situacao.UltimoBloqueio!.Motivo.Should().Be("pendência vencida");
        situacao.UltimoBloqueio.UsuarioId.Should().Be(Ator.Sistema.UsuarioId);
        situacao.UltimoBloqueio.UsuarioEmail.Should().Be("sistema@duplachance");
        situacao.UltimoBloqueio.EstadoAnterior.Should().Be(EstadoConta.Pendente);
    }

    [Fact]
    public void Pendencia_que_vence_com_a_conta_ja_bloqueada_nao_gera_novo_bloqueio()
    {
        var pendencia = Fechar(resultado: -50m).PendenciaCriada!;
        new BloqueioService(_bancoCarteira.Db, new AuditoriaFalsa())
            .Bloquear(_cliente.Value, "manual", new Ator(Guid.NewGuid(), Perfis.Gerente), Corte.AddHours(1));

        _fechamento.VencerPendencias(pendencia.Prazo.AddHours(1)).Should().Be(1); // venceu, mas sem bloquear de novo

        Trilha(new FiltroAuditoria(Acao: AcaoAuditoria.ContaBloqueada)).Should().BeEmpty(); // o manual usou a auditoria falsa
    }

    [Fact]
    public void Antes_do_prazo_nada_vence_nem_e_auditado()
    {
        var pendencia = Fechar(resultado: -50m).PendenciaCriada!;

        _fechamento.VencerPendencias(pendencia.Prazo.AddHours(-1)).Should().Be(0);

        Trilha(new FiltroAuditoria(Acao: AcaoAuditoria.ContaBloqueada)).Should().BeEmpty();
    }

    // --- filtro ---

    [Fact]
    public void Novas_acoes_entram_no_filtro_da_auditoria()
    {
        // O endpoint valida a acao com Enum.TryParse/IsDefined: FechamentoSemana passa a ser valida.
        Enum.GetNames<AcaoAuditoria>().Should().Contain("FechamentoSemana");
        Enum.TryParse<AcaoAuditoria>("fechamentosemana", ignoreCase: true, out var acao).Should().BeTrue();
        acao.Should().Be(AcaoAuditoria.FechamentoSemana);

        var pendencia = Fechar(resultado: -50m).PendenciaCriada!;
        _fechamento.VencerPendencias(pendencia.Prazo.AddHours(1));

        Trilha(new FiltroAuditoria(Acao: AcaoAuditoria.FechamentoSemana)).Should().ContainSingle()
            .Which.Acao.Should().Be(AcaoAuditoria.FechamentoSemana);
        Trilha(new FiltroAuditoria(Acao: AcaoAuditoria.ContaBloqueada)).Should().ContainSingle();
        Trilha().Should().HaveCount(2);
    }
}
