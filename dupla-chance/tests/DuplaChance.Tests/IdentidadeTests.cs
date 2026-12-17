using DuplaChance.Identidade;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Xunit;

namespace DuplaChance.Tests;

// Cadastro, maioridade, regulamento, CPF e login. Cada teste tem o seu SQLite em memoria.
public sealed class IdentidadeTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 11, 24, 15, 0, 0, TimeSpan.Zero); // 12:00 em Brasilia

    // CPFs com digitos verificadores validos.
    private const string CpfValido = "529.982.247-25";
    private const string OutroCpfValido = "11144477735";

    private static readonly OpcoesJwt Jwt = new()
    {
        Emissor = "dupla-chance-api",
        Audiencia = "dupla-chance",
        Chave = "chave-de-teste-com-pelo-menos-32-bytes!!",
        ValidadeMinutos = 60,
    };

    private readonly IdentidadeDbTeste _banco = new();
    private readonly CadastroService _cadastro;

    public IdentidadeTests() => _cadastro = new CadastroService(_banco.Db);

    public void Dispose() => _banco.Dispose();

    private static DadosCadastroCliente Dados(
        string login = "maria@exemplo.com",
        string senha = "senha-forte-123",
        string cpf = CpfValido,
        DateOnly? nascimento = null,
        bool aceite = true)
        => new(login, senha, "Maria Silva", cpf, nascimento ?? new DateOnly(1990, 5, 10), "maria@exemplo.com", aceite,
            ContatoTeste.Celular, ContatoTeste.Endereco);

    private AutenticacaoService Autenticacao()
        => new(_banco.NovoContexto(), Options.Create(Jwt), new RelogioFixo(Agora));

    // --- cadastro ---

    [Fact]
    public void Cadastro_valido_cria_usuario_cliente_e_perfil_cliente()
    {
        var r = _cadastro.CadastrarCliente(Dados(login: "  Maria@Exemplo.COM "), Agora);

        r.Sucesso.Should().BeTrue();
        r.Usuario!.Perfil.Should().Be(Perfil.Cliente);
        r.Usuario.Login.Should().Be("maria@exemplo.com");
        r.Usuario.ClientId.Should().NotBeNull().And.NotBe(Guid.Empty);
        r.Usuario.CriadoEm.Should().Be(Agora);

        using var db = _banco.NovoContexto();
        var usuario = db.Usuarios.Single();
        usuario.Id.Should().Be(r.Usuario.UsuarioId);
        usuario.Perfil.Should().Be(Perfil.Cliente);
        usuario.SenhaHash.Should().NotBeNullOrEmpty().And.NotContain("senha-forte-123");

        var perfil = db.PerfisCliente.Single();
        perfil.UsuarioId.Should().Be(usuario.Id);
        perfil.ClientId.Should().Be(r.Usuario.ClientId!.Value);
        perfil.Cpf.Should().Be("52998224725");
        perfil.Nome.Should().Be("Maria Silva");
        perfil.DataNascimento.Should().Be(new DateOnly(1990, 5, 10));
        perfil.AceiteRegulamentoEm.Should().Be(Agora);
    }

    [Fact]
    public void Dois_cadastros_com_login_e_cpf_diferentes_geram_client_ids_diferentes()
    {
        var a = _cadastro.CadastrarCliente(Dados(), Agora);
        var b = _cadastro.CadastrarCliente(Dados(login: "joao@exemplo.com", cpf: OutroCpfValido), Agora);

        a.Sucesso.Should().BeTrue();
        b.Sucesso.Should().BeTrue();
        b.Usuario!.ClientId.Should().NotBe(a.Usuario!.ClientId!.Value);
    }

    [Fact]
    public void Menor_de_18_e_recusado()
    {
        // Faz 18 anos amanha (25/11/2026): ainda menor hoje.
        var r = _cadastro.CadastrarCliente(Dados(nascimento: new DateOnly(2008, 11, 25)), Agora);

        r.Sucesso.Should().BeFalse();
        r.Recusa.Should().Be(MotivoRecusaCadastro.MenorDeIdade);
        _banco.NovoContexto().Usuarios.Should().BeEmpty();
    }

    [Fact]
    public void Quem_faz_18_hoje_pode_se_cadastrar()
    {
        _cadastro.CadastrarCliente(Dados(nascimento: new DateOnly(2008, 11, 24)), Agora).Sucesso.Should().BeTrue();
    }

    [Fact]
    public void Maioridade_usa_a_data_de_Brasilia()
    {
        // 25/11 01:00 UTC ainda e 24/11 em Brasilia: quem faz 18 no dia 25 continua menor.
        var quaseMeiaNoite = new DateTimeOffset(2026, 11, 25, 1, 0, 0, TimeSpan.Zero);
        CadastroService.MaiorDeIdade(new DateOnly(2008, 11, 25), quaseMeiaNoite).Should().BeFalse();
        CadastroService.MaiorDeIdade(new DateOnly(2008, 11, 25), quaseMeiaNoite.AddHours(3)).Should().BeTrue();
    }

    [Fact]
    public void Sem_aceite_do_regulamento_e_recusado()
    {
        var r = _cadastro.CadastrarCliente(Dados(aceite: false), Agora);

        r.Sucesso.Should().BeFalse();
        r.Recusa.Should().Be(MotivoRecusaCadastro.RegulamentoNaoAceito);
        _banco.NovoContexto().Usuarios.Should().BeEmpty();
    }

    [Theory]
    [InlineData("529.982.247-26")] // ultimo digito verificador errado
    [InlineData("529.982.247-15")] // primeiro digito verificador errado
    [InlineData("111.111.111-11")] // sequencia repetida
    [InlineData("5299822472")]     // 10 digitos
    [InlineData("529.982.24725")]  // mascara incompleta
    [InlineData("52998224a25")]
    [InlineData("")]
    public void Cpf_invalido_e_recusado(string cpf)
    {
        var r = _cadastro.CadastrarCliente(Dados(cpf: cpf), Agora);

        r.Sucesso.Should().BeFalse();
        r.Recusa.Should().Be(MotivoRecusaCadastro.CpfInvalido);
        _banco.NovoContexto().Usuarios.Should().BeEmpty();
    }

    [Fact]
    public void Login_duplicado_e_recusado_mesmo_com_maiusculas()
    {
        _cadastro.CadastrarCliente(Dados(), Agora).Sucesso.Should().BeTrue();

        var r = _cadastro.CadastrarCliente(Dados(login: "MARIA@exemplo.com", cpf: OutroCpfValido), Agora);

        r.Sucesso.Should().BeFalse();
        r.Recusa.Should().Be(MotivoRecusaCadastro.LoginEmUso);
        _banco.NovoContexto().Usuarios.Should().HaveCount(1);
    }

    [Fact]
    public void Cpf_duplicado_e_recusado_com_ou_sem_mascara()
    {
        _cadastro.CadastrarCliente(Dados(), Agora).Sucesso.Should().BeTrue();

        var r = _cadastro.CadastrarCliente(Dados(login: "outra@exemplo.com", cpf: "52998224725"), Agora);

        r.Sucesso.Should().BeFalse();
        r.Recusa.Should().Be(MotivoRecusaCadastro.CpfEmUso);
        _banco.NovoContexto().PerfisCliente.Should().HaveCount(1);
    }

    [Fact]
    public void Indices_unicos_de_login_e_cpf_valem_no_banco()
    {
        // Sem passar pela checagem do servico: o banco sozinho barra login e CPF repetidos.
        _cadastro.CadastrarCliente(Dados(), Agora).Sucesso.Should().BeTrue();

        using (var db = _banco.NovoContexto())
        {
            db.Usuarios.Add(new Usuario("maria@exemplo.com", "x", Perfil.Admin, Agora));
            db.Invoking(d => d.SaveChanges()).Should().Throw<DbUpdateException>();
        }
        using (var db = _banco.NovoContexto())
        {
            var u = new Usuario("joao@exemplo.com", "x", Perfil.Cliente, Agora);
            db.Usuarios.Add(u);
            db.PerfisCliente.Add(new PerfilCliente(u.Id, Guid.NewGuid(), "Joao", "52998224725", new DateOnly(1990, 1, 1), "pix", Agora));
            db.Invoking(d => d.SaveChanges()).Should().Throw<DbUpdateException>();
        }
    }

    // --- login ---

    [Fact]
    public async Task Login_com_senha_correta_devolve_token_com_sub_perfil_e_client_id()
    {
        var cadastro = _cadastro.CadastrarCliente(Dados(), Agora).Usuario!;

        var t = Autenticacao().Autenticar("Maria@Exemplo.com", "senha-forte-123").Token;

        t.Should().NotBeNull();
        t!.UsuarioId.Should().Be(cadastro.UsuarioId);
        t.Perfil.Should().Be(Perfil.Cliente);
        t.ClientId.Should().Be(cadastro.ClientId);
        t.ExpiraEm.Should().Be(Agora.AddMinutes(60));

        // O token e valido para os mesmos parametros que o JwtBearer da API usa.
        var parametros = AutenticacaoService.ParametrosDeValidacao(Jwt);
        parametros.LifetimeValidator = (nb, exp, _, _) => nb <= Agora.UtcDateTime && Agora.UtcDateTime < exp;
        var v = await new JsonWebTokenHandler().ValidateTokenAsync(t.Token, parametros);
        v.IsValid.Should().BeTrue(v.Exception?.Message);
        v.Claims["sub"].Should().Be(cadastro.UsuarioId.ToString());
        v.Claims["email"].Should().Be("maria@exemplo.com");
        v.Claims["perfil"].Should().Be("Cliente");
        v.Claims["clientId"].Should().Be(cadastro.ClientId!.Value.ToString());
    }

    [Fact]
    public void Token_de_gerente_nao_tem_client_id()
    {
        using (var db = _banco.NovoContexto())
        {
            db.Usuarios.Add(new CadastroService(db).CriarUsuario("gerente@exemplo.com", "Gerente@dev123", Perfil.Gerente, Agora));
            db.SaveChanges();
        }

        var t = Autenticacao().Autenticar("gerente@exemplo.com", "Gerente@dev123").Token;

        t.Should().NotBeNull();
        t!.ClientId.Should().BeNull();
        var token = new JsonWebToken(t.Token);
        token.GetClaim("perfil").Value.Should().Be("Gerente");
        token.TryGetClaim("clientId", out _).Should().BeFalse();
    }

    [Fact]
    public void Login_com_senha_errada_e_recusado()
    {
        _cadastro.CadastrarCliente(Dados(), Agora).Sucesso.Should().BeTrue();

        Autenticacao().Autenticar("maria@exemplo.com", "senha-errada").Token.Should().BeNull();
    }

    [Fact]
    public void Login_inexistente_e_recusado()
    {
        Autenticacao().Autenticar("ninguem@exemplo.com", "qualquer-coisa").Token.Should().BeNull();
    }
}
