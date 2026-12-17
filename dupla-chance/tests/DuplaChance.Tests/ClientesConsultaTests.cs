using DuplaChance.Identidade;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// GET /api/identidade/clientes, no nivel de servico (a protecao por perfil e conferida no Swagger).
public sealed class ClientesConsultaTests : IDisposable
{
    private static readonly DateTimeOffset Dia1 = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly IdentidadeDbTeste _banco = new();
    private readonly CadastroService _cadastro;

    public ClientesConsultaTests() => _cadastro = new CadastroService(_banco.Db);

    public void Dispose() => _banco.Dispose();

    private UsuarioCriado Cadastrar(string nome, string login, string cpf, DateTimeOffset em)
    {
        var r = _cadastro.CadastrarCliente(
            new DadosCadastroCliente(login, "senha-forte-123", nome, cpf, new DateOnly(1990, 1, 1), login, true,
                ContatoTeste.Celular, ContatoTeste.Endereco), em);
        r.Sucesso.Should().BeTrue(r.Mensagem);
        return r.Usuario!;
    }

    [Fact]
    public void Sem_clientes_devolve_lista_vazia()
    {
        new ClientesConsulta(_banco.NovoContexto()).ListarClientes().Should().BeEmpty();
    }

    [Fact]
    public void Devolve_os_clientes_cadastrados_ordenados_por_data_de_cadastro()
    {
        // Cadastrados fora de ordem: a lista sai pela data de cadastro, nao pela ordem de insercao.
        var carla = Cadastrar("Carla", "carla@exemplo.com", "111.444.777-35", Dia1.AddDays(2));
        var ana = Cadastrar("Ana", "ana@exemplo.com", "529.982.247-25", Dia1);
        var bruno = Cadastrar("Bruno", "bruno@exemplo.com", "390.533.447-05", Dia1.AddHours(5));

        // Admin/Gerente nao tem PerfilCliente: nao aparecem na lista.
        using (var db = _banco.NovoContexto())
        {
            db.Usuarios.Add(new CadastroService(db).CriarUsuario("gerente@exemplo.com", "Gerente@dev123", Perfil.Gerente, Dia1.AddDays(-1)));
            db.SaveChanges();
        }

        var clientes = new ClientesConsulta(_banco.NovoContexto()).ListarClientes();

        clientes.Should().Equal(
            new ClienteResumo(ana.ClientId!.Value, ana.UsuarioId, "Ana", "ana@exemplo.com", "52998224725", Dia1),
            new ClienteResumo(bruno.ClientId!.Value, bruno.UsuarioId, "Bruno", "bruno@exemplo.com", "39053344705", Dia1.AddHours(5)),
            new ClienteResumo(carla.ClientId!.Value, carla.UsuarioId, "Carla", "carla@exemplo.com", "11144477735", Dia1.AddDays(2)));
    }

    [Fact]
    public void Cada_cliente_traz_o_usuarioId_do_proprio_login()
    {
        var ana = Cadastrar("Ana", "ana@exemplo.com", "529.982.247-25", Dia1);
        var bruno = Cadastrar("Bruno", "bruno@exemplo.com", "390.533.447-05", Dia1.AddHours(1));

        var clientes = new ClientesConsulta(_banco.NovoContexto()).ListarClientes();

        clientes.Single(c => c.Email == "ana@exemplo.com").UsuarioId.Should().Be(ana.UsuarioId);
        clientes.Single(c => c.Email == "bruno@exemplo.com").UsuarioId.Should().Be(bruno.UsuarioId);
        // usuarioId (login) e clientId (carteira) sao identificadores diferentes.
        clientes.Should().OnlyContain(c => c.UsuarioId != c.ClientId);
        using var db = _banco.NovoContexto();
        clientes.Should().OnlyContain(c => db.Usuarios.Any(u => u.Id == c.UsuarioId && u.Login == c.Email));
    }

    // --- GET /api/identidade/eu ---

    [Fact]
    public void Perfil_do_usuario_devolve_os_dados_do_cliente_pelo_id_do_usuario()
    {
        var ana = Cadastrar("Ana", "ana@exemplo.com", "529.982.247-25", Dia1);
        Cadastrar("Bruno", "bruno@exemplo.com", "390.533.447-05", Dia1.AddHours(1));

        var perfil = new ClientesConsulta(_banco.NovoContexto()).PerfilDoUsuario(ana.UsuarioId);

        perfil.Should().Be(new PerfilClienteDetalhe(
            ana.ClientId!.Value, "Ana", "ana@exemplo.com", "52998224725", "ana@exemplo.com", new DateOnly(1990, 1, 1), Dia1,
            "11912345678", new Endereco("01310100", "Avenida Paulista", "1000", "Apto 12", "Bela Vista", "São Paulo", "SP")));
    }

    [Fact]
    public void Usuario_sem_perfil_de_cliente_devolve_nulo()
    {
        Guid gerenteId;
        using (var db = _banco.NovoContexto())
        {
            var gerente = new CadastroService(db).CriarUsuario("gerente@exemplo.com", "Gerente@dev123", Perfil.Gerente, Dia1);
            db.Usuarios.Add(gerente);
            db.SaveChanges();
            gerenteId = gerente.Id;
        }

        new ClientesConsulta(_banco.NovoContexto()).PerfilDoUsuario(gerenteId).Should().BeNull();
    }

    [Fact]
    public void Usuario_inexistente_devolve_nulo()
    {
        Cadastrar("Ana", "ana@exemplo.com", "529.982.247-25", Dia1);

        new ClientesConsulta(_banco.NovoContexto()).PerfilDoUsuario(Guid.NewGuid()).Should().BeNull();
    }
}
