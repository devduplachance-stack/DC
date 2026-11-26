using DuplaChance.Identidade;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// 2FA por TOTP: o codigo, a habilitacao (iniciar + confirmar) e o login com e sem 2FA.
// O relogio e fixo, entao o teste sabe qual codigo vale em cada instante.
public sealed class DoisFatoresTests : IDisposable
{
    private const string SegredoDev = "JBSWY3DPEHPK3PXP"; // o mesmo do admin semeado em Development
    private static readonly DateTimeOffset Agora = new(2026, 11, 26, 15, 0, 10, TimeSpan.Zero);

    private static readonly OpcoesJwt Jwt = new()
    {
        Emissor = "dupla-chance-api",
        Audiencia = "dupla-chance",
        Chave = "chave-de-teste-com-pelo-menos-32-bytes!!",
        ValidadeMinutos = 60,
    };

    private readonly IdentidadeDbTeste _banco = new();
    private readonly RelogioFixo _relogio = new(Agora);

    public void Dispose() => _banco.Dispose();

    private AutenticacaoService Autenticacao() => new(_banco.NovoContexto(), Options.Create(Jwt), _relogio);
    private DoisFatoresService DoisFatores() => new(_banco.NovoContexto(), _relogio);

    /// <summary>Cria um usuario; com segredo, ja com 2FA ativo (como o admin semeado).</summary>
    private Guid CriarUsuario(string login, string senha, Perfil perfil, string? segredoAtivo = null)
    {
        using var db = _banco.NovoContexto();
        var u = new CadastroService(db).CriarUsuario(login, senha, perfil, Agora.AddDays(-1));
        if (segredoAtivo is not null)
        {
            u.IniciarTotp(segredoAtivo, ProtecaoSegredoTotp.EmMemoria);
            u.AtivarTotp();
        }
        db.Usuarios.Add(u);
        db.SaveChanges();
        return u.Id;
    }

    private Usuario Recarregar(Guid id) => _banco.NovoContexto().Usuarios.Find(id)!;

    // --- o codigo TOTP ---

    [Fact]
    public void Codigo_do_instante_e_valido()
    {
        CodigoTotp.Verificar(SegredoDev, CodigoTotp.Gerar(SegredoDev, Agora), Agora).Should().NotBeNull();
    }

    [Fact]
    public void Codigo_do_passo_anterior_ainda_vale_pela_folga_de_30s()
    {
        CodigoTotp.Verificar(SegredoDev, CodigoTotp.Gerar(SegredoDev, Agora.AddSeconds(-30)), Agora).Should().NotBeNull();
    }

    [Fact]
    public void Codigo_expirado_falha()
    {
        // Dois passos atras (60s+): fora da folga.
        CodigoTotp.Verificar(SegredoDev, CodigoTotp.Gerar(SegredoDev, Agora.AddSeconds(-90)), Agora).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("abcdef")]
    public void Codigo_mal_formado_falha(string? codigo)
    {
        CodigoTotp.Verificar(SegredoDev, codigo, Agora).Should().BeNull();
    }

    [Fact]
    public void Codigo_de_outro_segredo_falha()
    {
        var outro = CodigoTotp.NovoSegredo();
        CodigoTotp.Verificar(SegredoDev, CodigoTotp.Gerar(outro, Agora), Agora).Should().BeNull();
    }

    [Fact]
    public void Uri_otpauth_tem_emissor_login_e_segredo()
    {
        CodigoTotp.UriOtpAuth("admin@duplachance.dev", SegredoDev).Should().Be(
            "otpauth://totp/DuplaChance%3Aadmin%40duplachance.dev?secret=JBSWY3DPEHPK3PXP&issuer=DuplaChance&algorithm=SHA1&digits=6&period=30");
    }

    // --- habilitacao ---

    [Fact]
    public void Iniciar_e_confirmar_ativa_o_2FA()
    {
        var id = CriarUsuario("gerente@exemplo.com", "Gerente@dev123", Perfil.Gerente);

        var iniciado = DoisFatores().Iniciar(id).Iniciado!;
        iniciado.UriOtpAuth.Should().StartWith("otpauth://totp/DuplaChance%3Agerente%40exemplo.com?secret=" + iniciado.Segredo);
        Recarregar(id).TotpAtivo.Should().BeFalse(); // pendente ate confirmar

        DoisFatores().Confirmar(id, CodigoTotp.Gerar(iniciado.Segredo, Agora)).Sucesso.Should().BeTrue();

        var u = Recarregar(id);
        u.TotpAtivo.Should().BeTrue();
        u.TotpSegredo.Should().NotBe(iniciado.Segredo); // gravado cifrado
        ProtecaoSegredoTotp.EmMemoria.Revelar(u.TotpSegredo).Should().Be(iniciado.Segredo);
    }

    [Fact]
    public void Confirmar_com_codigo_errado_nao_ativa()
    {
        var id = CriarUsuario("gerente@exemplo.com", "Gerente@dev123", Perfil.Gerente);
        DoisFatores().Iniciar(id);

        var r = DoisFatores().Confirmar(id, "000000");

        r.Falha.Should().Be(FalhaDoisFatores.CodigoInvalido);
        Recarregar(id).TotpAtivo.Should().BeFalse();
    }

    [Fact]
    public void Confirmar_sem_iniciar_e_recusado()
    {
        var id = CriarUsuario("gerente@exemplo.com", "Gerente@dev123", Perfil.Gerente);

        DoisFatores().Confirmar(id, "123456").Falha.Should().Be(FalhaDoisFatores.NaoIniciado);
    }

    [Fact]
    public void Iniciar_com_2FA_ja_ativo_nao_troca_o_segredo()
    {
        var id = CriarUsuario("admin@exemplo.com", "Admin@dev123", Perfil.Admin, SegredoDev);

        DoisFatores().Iniciar(id).Falha.Should().Be(FalhaDoisFatores.JaAtivo);
        ProtecaoSegredoTotp.EmMemoria.Revelar(Recarregar(id).TotpSegredo).Should().Be(SegredoDev);
    }

    [Fact]
    public void Pendente_nao_muda_o_login()
    {
        // Iniciou e nao confirmou: o login segue sem pedir codigo.
        var id = CriarUsuario("gerente@exemplo.com", "Gerente@dev123", Perfil.Gerente);
        DoisFatores().Iniciar(id);

        Autenticacao().Autenticar("gerente@exemplo.com", "Gerente@dev123").Sucesso.Should().BeTrue();
    }

    // --- login ---

    [Fact]
    public void Login_com_2FA_sem_codigo_e_recusado_pedindo_o_codigo()
    {
        CriarUsuario("admin@exemplo.com", "Admin@dev123", Perfil.Admin, SegredoDev);

        var r = Autenticacao().Autenticar("admin@exemplo.com", "Admin@dev123");

        r.Sucesso.Should().BeFalse();
        r.Falha.Should().Be(FalhaLogin.CodigoObrigatorio);
    }

    [Fact]
    public void Login_com_2FA_e_codigo_certo_e_aceito()
    {
        CriarUsuario("admin@exemplo.com", "Admin@dev123", Perfil.Admin, SegredoDev);

        var r = Autenticacao().Autenticar("admin@exemplo.com", "Admin@dev123", CodigoTotp.Gerar(SegredoDev, Agora));

        r.Sucesso.Should().BeTrue();
        r.Token!.Perfil.Should().Be(Perfil.Admin);
    }

    [Fact]
    public void Login_com_2FA_e_codigo_errado_ou_expirado_e_recusado()
    {
        CriarUsuario("admin@exemplo.com", "Admin@dev123", Perfil.Admin, SegredoDev);

        Autenticacao().Autenticar("admin@exemplo.com", "Admin@dev123", "000000").Falha.Should().Be(FalhaLogin.CodigoInvalido);
        Autenticacao().Autenticar("admin@exemplo.com", "Admin@dev123", CodigoTotp.Gerar(SegredoDev, Agora.AddMinutes(-5)))
            .Falha.Should().Be(FalhaLogin.CodigoInvalido);
    }

    [Fact]
    public void O_mesmo_codigo_nao_entra_duas_vezes()
    {
        CriarUsuario("admin@exemplo.com", "Admin@dev123", Perfil.Admin, SegredoDev);
        var codigo = CodigoTotp.Gerar(SegredoDev, Agora);
        Autenticacao().Autenticar("admin@exemplo.com", "Admin@dev123", codigo).Sucesso.Should().BeTrue();

        Autenticacao().Autenticar("admin@exemplo.com", "Admin@dev123", codigo).Falha.Should().Be(FalhaLogin.CodigoInvalido);

        // O codigo do passo seguinte vale.
        _relogio.Agora = Agora.AddSeconds(30);
        Autenticacao().Autenticar("admin@exemplo.com", "Admin@dev123", CodigoTotp.Gerar(SegredoDev, _relogio.Agora))
            .Sucesso.Should().BeTrue();
    }

    [Fact]
    public void Senha_errada_com_2FA_da_a_falha_generica_e_nao_revela_o_2FA()
    {
        CriarUsuario("admin@exemplo.com", "Admin@dev123", Perfil.Admin, SegredoDev);

        Autenticacao().Autenticar("admin@exemplo.com", "senha-errada").Falha.Should().Be(FalhaLogin.CredenciaisInvalidas);
        Autenticacao().Autenticar("admin@exemplo.com", "senha-errada", CodigoTotp.Gerar(SegredoDev, Agora))
            .Falha.Should().Be(FalhaLogin.CredenciaisInvalidas);
    }

    [Fact]
    public void Usuario_sem_2FA_segue_como_antes_e_ignora_codigo()
    {
        CriarUsuario("gerente@exemplo.com", "Gerente@dev123", Perfil.Gerente);

        Autenticacao().Autenticar("gerente@exemplo.com", "Gerente@dev123").Sucesso.Should().BeTrue();
        Autenticacao().Autenticar("gerente@exemplo.com", "Gerente@dev123", "123456").Sucesso.Should().BeTrue();
        Autenticacao().Autenticar("gerente@exemplo.com", "errada").Falha.Should().Be(FalhaLogin.CredenciaisInvalidas);
    }

    // --- dev ---

    [Fact]
    public void Codigo_dev_devolve_o_codigo_atual_que_o_login_aceita()
    {
        CriarUsuario("admin@exemplo.com", "Admin@dev123", Perfil.Admin, SegredoDev);

        var dev = DoisFatores().CodigoAtualDev("ADMIN@exemplo.com")!.Value;

        dev.Codigo.Should().Be(CodigoTotp.Gerar(SegredoDev, Agora));
        dev.ValidoAte.Should().Be(new DateTimeOffset(2026, 11, 26, 15, 0, 30, TimeSpan.Zero));
        Autenticacao().Autenticar("admin@exemplo.com", "Admin@dev123", dev.Codigo).Sucesso.Should().BeTrue();
        DoisFatores().CodigoAtualDev("gerente-sem-2fa@exemplo.com").Should().BeNull();
    }
}
