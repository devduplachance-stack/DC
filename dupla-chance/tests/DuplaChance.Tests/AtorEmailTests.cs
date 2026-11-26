using System.Security.Claims;
using DuplaChance.Auditoria;
using DuplaChance.Carteira;
using DuplaChance.Seguranca;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// E-mail de quem fez a acao: lido do token, gravado na auditoria e no registro de bloqueio, e
// devolvido nas respostas. Registros sem e-mail (antigos ou token sem a claim) continuam validos.
public sealed class AtorEmailTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 11, 25, 15, 0, 0, TimeSpan.Zero);

    private readonly AuditoriaDbTeste _bancoAuditoria = new();
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Ator _gerente = new(Guid.NewGuid(), Perfis.Gerente, "gerente@duplachance.dev");

    public void Dispose()
    {
        _bancoAuditoria.Dispose();
        _bancoCarteira.Dispose();
    }

    private static ClaimsPrincipal Token(Guid id, string perfil, string? email)
    {
        var claims = new List<Claim> { new(ClaimsDuplaChance.Sub, id.ToString()), new(ClaimsDuplaChance.Perfil, perfil) };
        if (email is not null)
            claims.Add(new Claim(ClaimsDuplaChance.Email, email));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private List<RegistroAuditoria> Trilha()
        => new AuditoriaService(_bancoAuditoria.NovoContexto()).Consultar(new FiltroAuditoria()).ToList();

    // --- Ator do token ---

    [Fact]
    public void Ator_carrega_o_email_do_token()
    {
        var id = Guid.NewGuid();

        Token(id, Perfis.Gerente, "  gerente@duplachance.dev ").Ator()
            .Should().Be(new Ator(id, Perfis.Gerente, "gerente@duplachance.dev"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Token_sem_email_ainda_da_um_ator_valido_com_email_nulo(string? email)
    {
        var id = Guid.NewGuid();

        Token(id, Perfis.Admin, email).Ator().Should().Be(new Ator(id, Perfis.Admin, null));
    }

    [Fact]
    public void Email_maior_que_o_limite_e_descartado_em_vez_de_quebrar_a_gravacao()
    {
        var longo = new string('a', Ator.TamanhoMaximoEmail) + "@x.com";

        Token(Guid.NewGuid(), Perfis.Gerente, longo).Ator()!.Email.Should().BeNull();
    }

    // --- auditoria ---

    [Fact]
    public void Auditoria_grava_e_devolve_o_email_do_ator()
    {
        new BloqueioService(_bancoCarteira.Db, new AuditoriaService(_bancoAuditoria.Db))
            .Bloquear(_cliente, "conferencia", _gerente, Agora);

        var registro = Trilha().Should().ContainSingle().Subject;
        registro.AtorEmail.Should().Be("gerente@duplachance.dev");
        registro.AtorUsuarioId.Should().Be(_gerente.UsuarioId);

        var resposta = EventoAuditoriaResposta.De(registro);
        resposta.AtorEmail.Should().Be("gerente@duplachance.dev");
        resposta.AtorUsuarioId.Should().Be(_gerente.UsuarioId);
    }

    [Fact]
    public void Evento_sem_email_continua_valido_e_devolve_email_nulo()
    {
        var semEmail = _gerente with { Email = null };
        new AuditoriaService(_bancoAuditoria.Db).Registrar(new EventoAuditoria(
            AcaoAuditoria.CreditoLiberado, semEmail, _cliente, null, new Dictionary<string, string?> { ["valor"] = "10.00" }, Agora));

        var registro = Trilha().Should().ContainSingle().Subject;
        registro.AtorEmail.Should().BeNull();
        EventoAuditoriaResposta.De(registro).AtorEmail.Should().BeNull();
        EventoAuditoriaResposta.De(registro).AtorUsuarioId.Should().Be(_gerente.UsuarioId); // a tela cai para o id
    }

    // --- registro de bloqueio e GET /conta ---

    [Fact]
    public void Bloqueio_e_desbloqueio_gravam_o_email_e_a_gestao_recebe_no_detalhe_da_conta()
    {
        var bloqueios = new BloqueioService(_bancoCarteira.Db, new AuditoriaFalsa());
        var admin = new Ator(Guid.NewGuid(), Perfis.Admin, "admin@duplachance.dev");

        bloqueios.Bloquear(_cliente, "conferencia", _gerente, Agora);

        var ultimo = bloqueios.Situacao(_cliente).UltimoBloqueio!;
        ultimo.UsuarioEmail.Should().Be("gerente@duplachance.dev");
        BloqueioResposta.De(ultimo, gestao: true)
            .Should().Be(new BloqueioResposta(Agora, "conferencia", _gerente.UsuarioId, "gerente@duplachance.dev", false));

        bloqueios.Desbloquear(_cliente, null, admin, Agora.AddHours(1));
        bloqueios.Historico(_cliente).Select(h => h.UsuarioEmail)
            .Should().Equal("gerente@duplachance.dev", "admin@duplachance.dev");
    }

    [Fact]
    public void Cliente_nao_recebe_o_email_de_quem_bloqueou()
    {
        var bloqueios = new BloqueioService(_bancoCarteira.Db, new AuditoriaFalsa());
        bloqueios.Bloquear(_cliente, "conferencia", _gerente, Agora);

        BloqueioResposta.De(bloqueios.Situacao(_cliente).UltimoBloqueio!, gestao: false)
            .Should().Be(new BloqueioResposta(Agora, null, null, null, null));
    }

    [Fact]
    public void Registro_de_bloqueio_antigo_sem_email_continua_valido()
    {
        // Como um registro gravado antes da coluna existir: sem e-mail.
        var conta = new Conta(_cliente, Agora.AddDays(-1));
        conta.Bloquear();
        _bancoCarteira.Db.Contas.Add(conta);
        _bancoCarteira.Db.Bloqueios.Add(new RegistroBloqueio(
            _cliente, AcaoBloqueio.Bloqueio, "antigo", _gerente.UsuarioId, EstadoConta.Ativa, Agora));
        _bancoCarteira.Db.SaveChanges();

        var bloqueios = new BloqueioService(_bancoCarteira.Db, new AuditoriaFalsa());
        var resposta = BloqueioResposta.De(bloqueios.Situacao(_cliente).UltimoBloqueio!, gestao: true);

        resposta.BloqueadoPorEmail.Should().BeNull();
        resposta.BloqueadoPor.Should().Be(_gerente.UsuarioId); // a tela cai para o id

        // E ainda da para desbloquear normalmente.
        bloqueios.Desbloquear(_cliente, null, _gerente, Agora).Sucesso.Should().BeTrue();
    }
}
