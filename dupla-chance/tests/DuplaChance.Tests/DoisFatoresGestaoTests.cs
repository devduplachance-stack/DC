using DuplaChance.Identidade;
using DuplaChance.Seguranca;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Gestao do 2FA: desativar (proprio usuario, senha + codigo), resetar e destravar (Admin), e o 2FA
// opcional no login (nenhum perfil e obrigado a ter). Relogio fixo.
public sealed class DoisFatoresGestaoTests : IDisposable
{
    private const string Segredo = "JBSWY3DPEHPK3PXP";
    private const string Senha = "Senha@dev123";
    private static readonly DateTimeOffset Inicio = new(2026, 11, 26, 15, 0, 10, TimeSpan.Zero);

    private static readonly OpcoesJwt Jwt = new()
    {
        Emissor = "dupla-chance-api",
        Audiencia = "dupla-chance",
        Chave = "chave-de-teste-com-pelo-menos-32-bytes!!",
        ValidadeMinutos = 60,
    };

    private readonly IdentidadeDbTeste _banco = new();
    private readonly RelogioFixo _relogio = new(Inicio);
    private readonly AuditoriaFalsa _auditoria = new();
    private readonly Ator _admin = new(Guid.NewGuid(), Perfis.Admin, "admin@duplachance.dev");

    public void Dispose() => _banco.Dispose();

    private DoisFatoresService Servico() => new(_banco.NovoContexto(), _relogio, _auditoria);
    private AutenticacaoService Autenticacao() => new(_banco.NovoContexto(), Options.Create(Jwt), _relogio);
    private string TotpAgora() => CodigoTotp.Gerar(Segredo, _relogio.Agora);
    private void ProximoPasso() => _relogio.Agora = _relogio.Agora.AddSeconds(30);
    private Usuario Recarregar(Guid id) => _banco.NovoContexto().Usuarios.Find(id)!;
    private int Codigos(Guid id) => _banco.NovoContexto().CodigosRecuperacao.Count(c => c.UsuarioId == id);

    private Guid CriarUsuario(string login, Perfil perfil)
    {
        using var db = _banco.NovoContexto();
        var u = new CadastroService(db).CriarUsuario(login, Senha, perfil, Inicio.AddDays(-1));
        db.Usuarios.Add(u);
        db.SaveChanges();
        return u.Id;
    }

    /// <summary>Usuario com 2FA ativo pelo fluxo real; o segredo e trocado pelo fixo para o teste gerar o TOTP.</summary>
    private (Guid Id, IReadOnlyList<string> Codigos) ComDoisFatores(string login, Perfil perfil)
    {
        var id = CriarUsuario(login, perfil);
        var segredo = Servico().Iniciar(id).Iniciado!.Segredo;
        var r = Servico().Confirmar(id, CodigoTotp.Gerar(segredo, _relogio.Agora));
        r.Sucesso.Should().BeTrue();
        ProximoPasso();
        using (var db = _banco.NovoContexto())
        {
            var u = db.Usuarios.Find(id)!;
            typeof(Usuario).GetProperty(nameof(Usuario.TotpSegredo))!.SetValue(u, ProtecaoSegredoTotp.EmMemoria.Proteger(Segredo));
            db.SaveChanges();
        }
        return (id, r.CodigosRecuperacao!);
    }

    private static Ator AtorDe(Guid id, string perfil) => new(id, perfil);

    // --- desativar (proprio usuario) ---

    [Fact]
    public void Desativar_com_senha_e_TOTP_certos_desliga_e_apaga_segredo_e_codigos()
    {
        var (id, _) = ComDoisFatores("gerente@exemplo.com", Perfil.Gerente);
        Codigos(id).Should().Be(10);

        var r = Servico().Desativar(id, Senha, TotpAgora(), AtorDe(id, Perfis.Gerente));

        r.Sucesso.Should().BeTrue();
        var u = Recarregar(id);
        u.TotpAtivo.Should().BeFalse();
        u.TotpSegredo.Should().BeNull();
        u.TotpUltimoPasso.Should().BeNull();
        Codigos(id).Should().Be(0);
        Autenticacao().Autenticar("gerente@exemplo.com", Senha).Sucesso.Should().BeTrue(); // login volta a ser so senha
    }

    [Fact]
    public void Desativar_aceita_codigo_de_recuperacao()
    {
        var (id, codigos) = ComDoisFatores("gerente@exemplo.com", Perfil.Gerente);

        Servico().Desativar(id, Senha, codigos[0], AtorDe(id, Perfis.Gerente)).Sucesso.Should().BeTrue();
        Recarregar(id).TotpAtivo.Should().BeFalse();
    }

    [Fact]
    public void Desativar_com_senha_errada_e_recusado_e_nada_muda()
    {
        var (id, _) = ComDoisFatores("gerente@exemplo.com", Perfil.Gerente);

        var r = Servico().Desativar(id, "senha-errada", TotpAgora(), AtorDe(id, Perfis.Gerente));

        r.Falha.Should().Be(FalhaDoisFatores.SenhaIncorreta);
        Recarregar(id).TotpAtivo.Should().BeTrue();
        Codigos(id).Should().Be(10);
        _auditoria.Eventos.Should().BeEmpty();
    }

    [Fact]
    public void Desativar_com_codigo_errado_e_recusado_e_nada_muda()
    {
        var (id, _) = ComDoisFatores("gerente@exemplo.com", Perfil.Gerente);

        Servico().Desativar(id, Senha, "000000", AtorDe(id, Perfis.Gerente)).Falha.Should().Be(FalhaDoisFatores.CodigoInvalido);
        Servico().Desativar(id, Senha, "", AtorDe(id, Perfis.Gerente)).Falha.Should().Be(FalhaDoisFatores.CodigoInvalido);

        Recarregar(id).TotpAtivo.Should().BeTrue();
    }

    [Fact]
    public void Senha_errada_no_desativar_conta_no_limite_de_tentativas()
    {
        var (id, _) = ComDoisFatores("gerente@exemplo.com", Perfil.Gerente);

        for (var i = 0; i < SegundoFator.MaximoFalhas - 1; i++)
            Servico().Desativar(id, "errada", TotpAgora(), AtorDe(id, Perfis.Gerente)).Falha.Should().Be(FalhaDoisFatores.SenhaIncorreta);
        Servico().Desativar(id, "errada", TotpAgora(), AtorDe(id, Perfis.Gerente)).Falha.Should().Be(FalhaDoisFatores.Bloqueado);

        // Bloqueado: nem senha + codigo certos passam.
        Servico().Desativar(id, Senha, TotpAgora(), AtorDe(id, Perfis.Gerente)).Falha.Should().Be(FalhaDoisFatores.Bloqueado);
    }

    [Fact]
    public void Desativar_sem_2FA_ativo_e_recusado()
    {
        var id = CriarUsuario("gerente@exemplo.com", Perfil.Gerente);

        Servico().Desativar(id, Senha, "123456", AtorDe(id, Perfis.Gerente)).Falha.Should().Be(FalhaDoisFatores.NaoAtivo);
    }

    [Fact]
    public void Admin_desativa_o_proprio_2FA_como_qualquer_perfil()
    {
        // O 2FA e opcional: o admin sai dele pelo mesmo caminho dos outros (senha + codigo).
        var (id, _) = ComDoisFatores("admin@exemplo.com", Perfil.Admin);

        Servico().Desativar(id, Senha, TotpAgora(), AtorDe(id, Perfis.Admin)).Falha.Should().BeNull();
        Recarregar(id).TotpAtivo.Should().BeFalse();
        Recarregar(id).TotpSegredo.Should().BeNull();
    }

    [Fact]
    public void Admin_desativar_continua_exigindo_senha_e_codigo()
    {
        var (id, _) = ComDoisFatores("admin@exemplo.com", Perfil.Admin);

        Servico().Desativar(id, "senha-errada", TotpAgora(), AtorDe(id, Perfis.Admin)).Falha.Should().Be(FalhaDoisFatores.SenhaIncorreta);
        Servico().Desativar(id, Senha, "000000", AtorDe(id, Perfis.Admin)).Falha.Should().Be(FalhaDoisFatores.CodigoInvalido);
        Recarregar(id).TotpAtivo.Should().BeTrue();
    }

    [Fact]
    public void Desativar_e_auditado_com_o_proprio_usuario_como_ator()
    {
        var (id, _) = ComDoisFatores("gerente@exemplo.com", Perfil.Gerente);
        var ator = new Ator(id, Perfis.Gerente, "gerente@exemplo.com");

        Servico().Desativar(id, Senha, TotpAgora(), ator);

        var e = _auditoria.Eventos.Should().ContainSingle().Subject;
        e.Acao.Should().Be(AcaoAuditoria.DoisFatoresDesativado);
        e.Ator.Should().Be(ator);
        e.ClienteId.Should().BeNull(); // gerente nao e cliente
        e.Detalhes["modo"].Should().Be("proprio usuario");
        e.Detalhes["usuarioAlvo"].Should().Be(id.ToString());
        e.Detalhes["loginAlvo"].Should().Be("gerente@exemplo.com");
    }

    // --- resetar (Admin) ---

    [Fact]
    public void Admin_reseta_o_2FA_de_um_usuario_e_audita()
    {
        var (id, codigos) = ComDoisFatores("gerente@exemplo.com", Perfil.Gerente);

        Servico().Resetar(id, _admin).Sucesso.Should().BeTrue();

        var u = Recarregar(id);
        u.TotpAtivo.Should().BeFalse();
        u.TotpSegredo.Should().BeNull();
        Codigos(id).Should().Be(0);
        Autenticacao().Autenticar("gerente@exemplo.com", Senha, codigos[0]).Sucesso.Should().BeTrue(); // sem 2FA, o codigo e ignorado

        var e = _auditoria.Eventos.Should().ContainSingle().Subject;
        e.Acao.Should().Be(AcaoAuditoria.DoisFatoresDesativado);
        e.Ator.Should().Be(_admin);
        e.Detalhes["modo"].Should().Be("reset pelo admin");
        e.Detalhes["perfilAlvo"].Should().Be("Gerente");
    }

    [Fact]
    public void Reset_de_cliente_leva_o_clientId_no_evento()
    {
        Guid usuarioId, clientId;
        using (var db = _banco.NovoContexto())
        {
            var r = new CadastroService(db).CadastrarCliente(
                new DadosCadastroCliente("maria@exemplo.com", Senha, "Maria", "529.982.247-25", new DateOnly(1990, 1, 1), "maria@exemplo.com", true,
                    ContatoTeste.Celular, ContatoTeste.Endereco), Inicio);
            usuarioId = r.Usuario!.UsuarioId;
            clientId = r.Usuario.ClientId!.Value;
        }
        var segredo = Servico().Iniciar(usuarioId).Iniciado!.Segredo;
        Servico().Confirmar(usuarioId, CodigoTotp.Gerar(segredo, _relogio.Agora));

        Servico().Resetar(usuarioId, _admin).Sucesso.Should().BeTrue();

        _auditoria.Eventos.Single().ClienteId.Should().Be(clientId);
    }

    [Fact]
    public void Reset_recusa_o_proprio_admin_usuario_sem_2FA_e_inexistente()
    {
        var semDoisFatores = CriarUsuario("gerente@exemplo.com", Perfil.Gerente);

        Servico().Resetar(_admin.UsuarioId, _admin).Falha.Should().Be(FalhaDoisFatores.ProibidoParaAdmin);
        Servico().Resetar(semDoisFatores, _admin).Falha.Should().Be(FalhaDoisFatores.NaoAtivo);
        Servico().Resetar(Guid.NewGuid(), _admin).Falha.Should().Be(FalhaDoisFatores.UsuarioNaoEncontrado);
        _auditoria.Eventos.Should().BeEmpty();
    }

    [Fact]
    public void Reset_tambem_limpa_2FA_iniciado_e_nao_confirmado()
    {
        var id = CriarUsuario("gerente@exemplo.com", Perfil.Gerente);
        Servico().Iniciar(id);

        Servico().Resetar(id, _admin).Sucesso.Should().BeTrue();
        Recarregar(id).TotpSegredo.Should().BeNull();
    }

    // --- destravar (Admin) ---

    [Fact]
    public void Admin_destrava_um_usuario_em_cooldown_e_o_codigo_certo_volta_a_valer()
    {
        var (id, _) = ComDoisFatores("gerente@exemplo.com", Perfil.Gerente);
        for (var i = 0; i < SegundoFator.MaximoFalhas; i++)
            Autenticacao().Autenticar("gerente@exemplo.com", Senha, "000000");
        Autenticacao().Autenticar("gerente@exemplo.com", Senha, TotpAgora()).Falha.Should().Be(FalhaLogin.Bloqueado);

        Servico().Destravar(id).Should().BeTrue();

        var u = Recarregar(id);
        u.TotpFalhas.Should().Be(0);
        u.TotpBloqueadoAte.Should().BeNull();
        Autenticacao().Autenticar("gerente@exemplo.com", Senha, TotpAgora()).Sucesso.Should().BeTrue();
    }

    [Fact]
    public void Destravar_quem_nao_esta_bloqueado_zera_o_contador_e_diz_que_nao_estava()
    {
        var (id, _) = ComDoisFatores("gerente@exemplo.com", Perfil.Gerente);
        Autenticacao().Autenticar("gerente@exemplo.com", Senha, "000000");

        Servico().Destravar(id).Should().BeFalse();
        Recarregar(id).TotpFalhas.Should().Be(0);
        Servico().Destravar(Guid.NewGuid()).Should().BeNull();
    }

    // --- 2FA opcional no login ---

    [Fact]
    public void Admin_sem_2FA_recebe_o_token_so_com_email_e_senha_como_o_gerente()
    {
        CriarUsuario("admin@exemplo.com", Perfil.Admin);
        CriarUsuario("gerente@exemplo.com", Perfil.Gerente);

        var admin = Autenticacao().Autenticar("admin@exemplo.com", Senha);
        var gerente = Autenticacao().Autenticar("gerente@exemplo.com", Senha);

        admin.Falha.Should().BeNull();
        admin.Token!.Perfil.Should().Be(Perfil.Admin);
        gerente.Token!.Perfil.Should().Be(Perfil.Gerente);
    }

    [Fact]
    public void Quem_ativou_o_2FA_continua_precisando_do_codigo_no_login()
    {
        // Opcional nao e desligado: com o 2FA ativo, o codigo segue obrigatorio para aquele usuario.
        ComDoisFatores("admin@exemplo.com", Perfil.Admin);

        Autenticacao().Autenticar("admin@exemplo.com", Senha).Falha.Should().Be(FalhaLogin.CodigoObrigatorio);
        Autenticacao().Autenticar("admin@exemplo.com", Senha, TotpAgora()).Token.Should().NotBeNull();
    }
}
