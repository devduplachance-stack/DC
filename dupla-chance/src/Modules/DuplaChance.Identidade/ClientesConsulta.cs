namespace DuplaChance.Identidade;

/// <summary>Cliente cadastrado, como o painel do gerente lista. CPF so com os 11 digitos.</summary>
public sealed record ClienteResumo(Guid ClientId, Guid UsuarioId, string Nome, string Email, string Cpf, DateTimeOffset CadastradoEm);

/// <summary>Perfil completo do cliente logado (GET /api/identidade/eu).</summary>
public sealed record PerfilClienteDetalhe(
    Guid ClientId, string Nome, string Email, string Cpf, string ChavePix, DateOnly DataNascimento, DateTimeOffset CadastradoEm,
    string? Celular = null, Endereco? Endereco = null);

/// <summary>Consultas de leitura sobre os clientes (painel do gerente). Nao altera nada.</summary>
public sealed class ClientesConsulta
{
    private readonly IdentidadeDbContext _db;

    public ClientesConsulta(IdentidadeDbContext db) => _db = db;

    /// <summary>Todos os clientes, do cadastro mais antigo ao mais recente.</summary>
    public IReadOnlyList<ClienteResumo> ListarClientes()
        => (from p in _db.PerfisCliente
            join u in _db.Usuarios on p.UsuarioId equals u.Id
            orderby u.CriadoEm, u.Id // Id desempata cadastros no mesmo instante
            select new ClienteResumo(p.ClientId, u.Id, p.Nome, u.Login, p.Cpf, u.CriadoEm))
           .ToList();

    /// <summary>Perfil de cliente do usuario. Usuario inexistente ou sem perfil de cliente (Admin/Gerente): null.</summary>
    public PerfilClienteDetalhe? PerfilDoUsuario(Guid usuarioId)
        => (from p in _db.PerfisCliente
            join u in _db.Usuarios on p.UsuarioId equals u.Id
            where u.Id == usuarioId
            select new { p, u.Login, u.CriadoEm })
           .AsEnumerable()
           .Select(x => new PerfilClienteDetalhe(x.p.ClientId, x.p.Nome, x.Login, x.p.Cpf, x.p.ChavePix, x.p.DataNascimento, x.CriadoEm,
               x.p.Celular, x.p.Endereco))
           .SingleOrDefault();
}
