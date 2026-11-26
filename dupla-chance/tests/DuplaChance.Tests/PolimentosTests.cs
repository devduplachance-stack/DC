using DuplaChance.Auditoria;
using DuplaChance.Carteira;
using DuplaChance.Identidade;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// GET /2fa/status e o sinal de "ator Sistema" nas respostas de auditoria e do bloqueio (GET /conta).
public sealed class PolimentosTests : IDisposable
{
    private static readonly DateTimeOffset Corte = new(2026, 11, 22, 23, 59, 0, TimeSpan.FromHours(-3));

    private readonly IdentidadeDbTeste _bancoIdentidade = new();
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly AuditoriaDbTeste _bancoAuditoria = new();
    private readonly RelogioFixo _relogio = new(new DateTimeOffset(2026, 11, 26, 15, 0, 10, TimeSpan.Zero));
    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Ator _gerente = new(Guid.NewGuid(), Perfis.Gerente, "gerente@duplachance.dev");

    public void Dispose()
    {
        _bancoIdentidade.Dispose();
        _bancoCarteira.Dispose();
        _bancoAuditoria.Dispose();
    }

    private sealed class Prejuizo : IBilheteConsulta
    {
        public Money SomaStakesAbertos(ClientId cliente, DateTimeOffset corte) => Money.Zero;
        public Money ResultadoLiquidado(ClientId cliente, DateTimeOffset inicio, DateTimeOffset corte) => new(-30m);
    }

    // --- GET /2fa/status ---

    [Fact]
    public void Status_reflete_2FA_inativo_pendente_e_ativo()
    {
        Guid id;
        using (var db = _bancoIdentidade.NovoContexto())
        {
            var u = new CadastroService(db).CriarUsuario("gerente@exemplo.com", "Gerente@dev123", Perfil.Gerente, _relogio.Agora);
            db.Usuarios.Add(u);
            db.SaveChanges();
            id = u.Id;
        }
        DoisFatoresService Servico() => new(_bancoIdentidade.NovoContexto(), _relogio);

        Servico().Ativo(id).Should().BeFalse();

        var segredo = Servico().Iniciar(id).Iniciado!.Segredo;
        Servico().Ativo(id).Should().BeFalse(); // iniciado e nao confirmado

        Servico().Confirmar(id, CodigoTotp.Gerar(segredo, _relogio.Agora)).Sucesso.Should().BeTrue();
        Servico().Ativo(id).Should().BeTrue();
    }

    [Fact]
    public void Status_de_usuario_inexistente_e_nulo()
    {
        new DoisFatoresService(_bancoIdentidade.NovoContexto(), _relogio).Ativo(Guid.NewGuid()).Should().BeNull();
    }

    // --- sinal de Sistema na auditoria ---

    [Fact]
    public void AtorSistema_vem_true_nos_eventos_automaticos_e_false_nos_manuais()
    {
        var auditoria = new AuditoriaService(_bancoAuditoria.Db);
        var fechamento = new FechamentoService(_bancoCarteira.Db, new Prejuizo(), auditoria);
        var bloqueios = new BloqueioService(_bancoCarteira.Db, auditoria);

        var pendencia = fechamento.FecharSemana(new ClientId(_cliente), Corte.AddDays(-7), Corte).PendenciaCriada!; // Sistema
        fechamento.VencerPendencias(pendencia.Prazo.AddHours(1));                                                // Sistema
        bloqueios.Desbloquear(_cliente, "acerto", _gerente, pendencia.Prazo.AddHours(2));                        // manual

        var eventos = new AuditoriaService(_bancoAuditoria.NovoContexto()).Consultar(new FiltroAuditoria())
            .Select(EventoAuditoriaResposta.De).ToList();

        eventos.Select(e => (e.Acao, e.AtorSistema)).Should().BeEquivalentTo(new[]
        {
            ("FechamentoSemana", true),
            ("ContaBloqueada", true),
            ("ContaDesbloqueada", false),
        });
    }

    // --- sinal de Sistema no detalhe do bloqueio (GET /conta) ---

    [Fact]
    public void BloqueadoPorSistema_true_no_bloqueio_automatico_para_a_gestao_e_nulo_para_o_cliente()
    {
        var fechamento = new FechamentoService(_bancoCarteira.Db, new Prejuizo());
        var pendencia = fechamento.FecharSemana(new ClientId(_cliente), Corte.AddDays(-7), Corte).PendenciaCriada!;
        fechamento.VencerPendencias(pendencia.Prazo.AddHours(1));

        var ultimo = new BloqueioService(_bancoCarteira.Db, new AuditoriaFalsa()).Situacao(_cliente).UltimoBloqueio!;

        BloqueioResposta.De(ultimo, gestao: true).BloqueadoPorSistema.Should().BeTrue();
        BloqueioResposta.De(ultimo, gestao: false).BloqueadoPorSistema.Should().BeNull();
    }

    [Fact]
    public void BloqueadoPorSistema_false_no_bloqueio_manual()
    {
        var bloqueios = new BloqueioService(_bancoCarteira.Db, new AuditoriaFalsa());
        bloqueios.Bloquear(_cliente, "conferencia", _gerente, _relogio.Agora);

        BloqueioResposta.De(bloqueios.Situacao(_cliente).UltimoBloqueio!, gestao: true).BloqueadoPorSistema.Should().BeFalse();
    }
}
