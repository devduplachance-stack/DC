using DuplaChance.Identidade;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Endurecimento do 2FA: limite de tentativas (5 falhas -> 15 min de bloqueio, contando TOTP e
// codigo de recuperacao juntos) e codigos de recuperacao de uso unico. Relogio fixo.
public sealed class DoisFatoresProtecaoTests : IDisposable
{
    private const string Segredo = "JBSWY3DPEHPK3PXP";
    private const string Login = "admin@exemplo.com";
    private const string Senha = "Admin@dev123";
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

    public void Dispose() => _banco.Dispose();

    private AutenticacaoService Autenticacao() => new(_banco.NovoContexto(), Options.Create(Jwt), _relogio);
    private DoisFatoresService DoisFatores() => new(_banco.NovoContexto(), _relogio);
    private ResultadoLogin Entrar(string? codigo) => Autenticacao().Autenticar(Login, Senha, codigo);
    private string TotpAgora() => CodigoTotp.Gerar(Segredo, _relogio.Agora);

    /// <summary>Avanca para o proximo passo de 30s (o TOTP anterior ja foi usado e nao vale de novo).</summary>
    private void ProximoPasso() => _relogio.Agora = _relogio.Agora.AddSeconds(30);

    /// <summary>Usuario com 2FA ativo pelo fluxo real (iniciar + confirmar); devolve o id e os codigos de recuperacao.</summary>
    private (Guid Id, IReadOnlyList<string> Codigos) UsuarioComDoisFatores()
    {
        Guid id;
        using (var db = _banco.NovoContexto())
        {
            var u = new CadastroService(db).CriarUsuario(Login, Senha, Perfil.Admin, Inicio.AddDays(-1));
            db.Usuarios.Add(u);
            db.SaveChanges();
            id = u.Id;
        }
        var segredo = DoisFatores().Iniciar(id).Iniciado!.Segredo;
        var r = DoisFatores().Confirmar(id, CodigoTotp.Gerar(segredo, _relogio.Agora));
        r.Sucesso.Should().BeTrue();
        ProximoPasso();
        // Troca o segredo aleatorio pelo fixo, para os testes gerarem o TOTP sem guardar estado.
        using (var db = _banco.NovoContexto())
        {
            var u = db.Usuarios.Find(id)!;
            typeof(Usuario).GetProperty(nameof(Usuario.TotpSegredo))!.SetValue(u, ProtecaoSegredoTotp.EmMemoria.Proteger(Segredo));
            db.SaveChanges();
        }
        return (id, r.CodigosRecuperacao!);
    }

    private Usuario Recarregar(Guid id) => _banco.NovoContexto().Usuarios.Find(id)!;

    // --- lockout ---

    [Fact]
    public void Cinco_codigos_errados_bloqueiam_e_o_codigo_certo_e_recusado_no_cooldown()
    {
        var (id, _) = UsuarioComDoisFatores();

        for (var i = 0; i < SegundoFator.MaximoFalhas - 1; i++)
            Entrar("000000").Falha.Should().Be(FalhaLogin.CodigoInvalido);
        var quinta = Entrar("000000");

        quinta.Falha.Should().Be(FalhaLogin.Bloqueado);
        quinta.Mensagem.Should().Be("muitas tentativas de código: tente novamente em 15 min");
        Recarregar(id).TotpBloqueadoAte.Should().Be(_relogio.Agora + SegundoFator.Cooldown);

        // Durante o cooldown: nem o codigo certo, nem o de recuperacao, nem "sem codigo" passam.
        _relogio.Agora = _relogio.Agora.AddMinutes(10);
        var certo = Entrar(TotpAgora());
        certo.Falha.Should().Be(FalhaLogin.Bloqueado);
        certo.Mensagem.Should().Be("muitas tentativas de código: tente novamente em 5 min");
        Entrar(null).Falha.Should().Be(FalhaLogin.Bloqueado);
    }

    [Fact]
    public void Depois_do_cooldown_o_codigo_certo_entra_e_ha_5_tentativas_novas()
    {
        UsuarioComDoisFatores();
        for (var i = 0; i < SegundoFator.MaximoFalhas; i++)
            Entrar("000000");

        _relogio.Agora = _relogio.Agora + SegundoFator.Cooldown; // fim exato do bloqueio

        Entrar(TotpAgora()).Sucesso.Should().BeTrue();
    }

    [Fact]
    public void Codigo_recusado_durante_o_bloqueio_nao_prolonga_o_bloqueio()
    {
        var (id, _) = UsuarioComDoisFatores();
        for (var i = 0; i < SegundoFator.MaximoFalhas; i++)
            Entrar("000000");
        var ate = Recarregar(id).TotpBloqueadoAte;

        _relogio.Agora = _relogio.Agora.AddMinutes(1);
        Entrar("000000");

        Recarregar(id).TotpBloqueadoAte.Should().Be(ate);
    }

    [Fact]
    public void Senha_errada_durante_o_bloqueio_continua_dando_a_falha_generica()
    {
        UsuarioComDoisFatores();
        for (var i = 0; i < SegundoFator.MaximoFalhas; i++)
            Entrar("000000");

        Autenticacao().Autenticar(Login, "senha-errada", TotpAgora()).Falha.Should().Be(FalhaLogin.CredenciaisInvalidas);
    }

    [Fact]
    public void Sucesso_zera_o_contador()
    {
        var (id, _) = UsuarioComDoisFatores();
        for (var i = 0; i < SegundoFator.MaximoFalhas - 1; i++)
            Entrar("000000");
        Recarregar(id).TotpFalhas.Should().Be(4);

        Entrar(TotpAgora()).Sucesso.Should().BeTrue();
        Recarregar(id).TotpFalhas.Should().Be(0);

        // Mais 4 erros depois do sucesso ainda nao bloqueiam.
        for (var i = 0; i < SegundoFator.MaximoFalhas - 1; i++)
            Entrar("000000").Falha.Should().Be(FalhaLogin.CodigoInvalido);
    }

    [Fact]
    public void Faltar_o_codigo_nao_conta_como_falha()
    {
        var (id, _) = UsuarioComDoisFatores();

        for (var i = 0; i < 10; i++)
            Entrar(null).Falha.Should().Be(FalhaLogin.CodigoObrigatorio);

        Recarregar(id).TotpFalhas.Should().Be(0);
    }

    [Fact]
    public void Lockout_soma_falhas_de_TOTP_e_de_codigo_de_recuperacao()
    {
        UsuarioComDoisFatores();

        Entrar("000000").Falha.Should().Be(FalhaLogin.CodigoInvalido);         // TOTP errado
        Entrar("ABCDE-FGHJK").Falha.Should().Be(FalhaLogin.CodigoInvalido);    // recuperacao inexistente
        Entrar("111111").Falha.Should().Be(FalhaLogin.CodigoInvalido);
        Entrar("ZZZZZ-ZZZZZ").Falha.Should().Be(FalhaLogin.CodigoInvalido);

        Entrar("PQRST-UVWXY").Falha.Should().Be(FalhaLogin.Bloqueado);         // 5a falha, de recuperacao
    }

    [Fact]
    public void Confirmacao_tambem_tem_limite_de_tentativas()
    {
        Guid id;
        using (var db = _banco.NovoContexto())
        {
            var u = new CadastroService(db).CriarUsuario("gerente@exemplo.com", "Gerente@dev123", Perfil.Gerente, Inicio);
            db.Usuarios.Add(u);
            db.SaveChanges();
            id = u.Id;
        }
        var segredo = DoisFatores().Iniciar(id).Iniciado!.Segredo;

        for (var i = 0; i < SegundoFator.MaximoFalhas - 1; i++)
            DoisFatores().Confirmar(id, "000000").Falha.Should().Be(FalhaDoisFatores.CodigoInvalido);
        DoisFatores().Confirmar(id, "000000").Falha.Should().Be(FalhaDoisFatores.Bloqueado);

        DoisFatores().Confirmar(id, CodigoTotp.Gerar(segredo, _relogio.Agora)).Falha.Should().Be(FalhaDoisFatores.Bloqueado);
        Recarregar(id).TotpAtivo.Should().BeFalse();
    }

    // --- codigos de recuperacao ---

    [Fact]
    public void Confirmar_devolve_10_codigos_e_guarda_so_os_hashes()
    {
        var (id, codigos) = UsuarioComDoisFatores();

        codigos.Should().HaveCount(CodigoRecuperacao.QuantidadePorConjunto).And.OnlyHaveUniqueItems();
        codigos.Should().OnlyContain(c => c.Length == 11 && c[5] == '-');

        var guardados = _banco.NovoContexto().CodigosRecuperacao.Where(c => c.UsuarioId == id).ToList();
        guardados.Should().HaveCount(10).And.OnlyContain(c => c.UsadoEm == null);
        guardados.Select(g => g.Hash).Should().NotIntersectWith(codigos)
            .And.NotIntersectWith(codigos.Select(c => c.Replace("-", "")));
    }

    [Fact]
    public void Codigo_de_recuperacao_entra_uma_vez_e_falha_na_segunda()
    {
        var (id, codigos) = UsuarioComDoisFatores();

        Entrar(codigos[0]).Sucesso.Should().BeTrue();
        Entrar(codigos[0]).Falha.Should().Be(FalhaLogin.CodigoInvalido);

        _banco.NovoContexto().CodigosRecuperacao.Count(c => c.UsuarioId == id && c.UsadoEm != null).Should().Be(1);
        Entrar(codigos[1]).Sucesso.Should().BeTrue(); // os outros seguem valendo
    }

    [Fact]
    public void Codigo_de_recuperacao_aceita_minusculas_espacos_e_sem_hifen()
    {
        var (_, codigos) = UsuarioComDoisFatores();

        Entrar(" " + codigos[2].Replace("-", "").ToLowerInvariant() + " ").Sucesso.Should().BeTrue();
    }

    [Fact]
    public void Regenerar_exige_TOTP_valido_e_invalida_os_codigos_antigos()
    {
        var (id, antigos) = UsuarioComDoisFatores();

        // Codigo de recuperacao nao serve para regenerar; TOTP errado tambem nao.
        DoisFatores().RegenerarCodigosRecuperacao(id, antigos[0]).Falha.Should().Be(FalhaDoisFatores.CodigoInvalido);
        DoisFatores().RegenerarCodigosRecuperacao(id, "000000").Falha.Should().Be(FalhaDoisFatores.CodigoInvalido);

        var r = DoisFatores().RegenerarCodigosRecuperacao(id, TotpAgora());
        r.Sucesso.Should().BeTrue();
        var novos = r.CodigosRecuperacao!;
        novos.Should().HaveCount(10).And.NotIntersectWith(antigos);
        ProximoPasso();

        Entrar(antigos[3]).Falha.Should().Be(FalhaLogin.CodigoInvalido);
        Entrar(novos[0]).Sucesso.Should().BeTrue();
        _banco.NovoContexto().CodigosRecuperacao.Count(c => c.UsuarioId == id).Should().Be(10);
    }

    [Fact]
    public void Regenerar_sem_2FA_ativo_e_recusado()
    {
        Guid id;
        using (var db = _banco.NovoContexto())
        {
            var u = new CadastroService(db).CriarUsuario("sem2fa@exemplo.com", "Senha@dev123", Perfil.Gerente, Inicio);
            db.Usuarios.Add(u);
            db.SaveChanges();
            id = u.Id;
        }

        DoisFatores().RegenerarCodigosRecuperacao(id, "123456").Falha.Should().Be(FalhaDoisFatores.NaoAtivo);
    }
}
