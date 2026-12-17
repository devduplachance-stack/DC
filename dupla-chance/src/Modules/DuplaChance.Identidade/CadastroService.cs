using System.Net.Mail;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Identidade;

/// <summary>Dados que o cliente informa no cadastro. Tambem e o corpo do POST /api/identidade/cadastro.</summary>
public sealed record DadosCadastroCliente(
    string Login,
    string Senha,
    string Nome,
    string Cpf,
    DateOnly DataNascimento,
    string ChavePix,
    bool AceiteRegulamento);

public enum MotivoRecusaCadastro
{
    DadosInvalidos,
    CpfInvalido,
    MenorDeIdade,
    RegulamentoNaoAceito,
    LoginEmUso,
    CpfEmUso,
}

/// <summary>Usuario recem-criado, sem a senha nem o hash.</summary>
public sealed record UsuarioCriado(Guid UsuarioId, string Login, Perfil Perfil, Guid? ClientId, DateTimeOffset CriadoEm);

public sealed record ResultadoCadastro(UsuarioCriado? Usuario, MotivoRecusaCadastro? Recusa, string? Mensagem)
{
    public bool Sucesso => Usuario is not null;
    internal static ResultadoCadastro Ok(UsuarioCriado u) => new(u, null, null);
    internal static ResultadoCadastro Recusado(MotivoRecusaCadastro motivo, string mensagem) => new(null, motivo, mensagem);
}

/// <summary>
/// Cadastro de cliente: valida, hasheia a senha e cria Usuario(Cliente) + PerfilCliente numa
/// unica gravacao. O "agora" vem de fora (maioridade e carimbos), nunca do relogio do sistema.
/// </summary>
public sealed class CadastroService
{
    public const int IdadeMinima = 18;
    public const int TamanhoMinimoSenha = 8;

    // Data civil do cadastro em Brasilia (UTC-3, sem horario de verao desde 2019), igual ao fechamento.
    private static readonly TimeSpan OffsetBrasilia = TimeSpan.FromHours(-3);

    private readonly IdentidadeDbContext _db;
    private readonly IPasswordHasher<Usuario> _hasher;

    public CadastroService(IdentidadeDbContext db, IPasswordHasher<Usuario>? hasher = null)
    {
        _db = db;
        _hasher = hasher ?? new PasswordHasher<Usuario>();
    }

    public ResultadoCadastro CadastrarCliente(DadosCadastroCliente dados, DateTimeOffset agora)
    {
        if (string.IsNullOrWhiteSpace(dados.Login) || !EmailValido(dados.Login))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, "login deve ser um e-mail valido");
        if (string.IsNullOrEmpty(dados.Senha) || dados.Senha.Length < TamanhoMinimoSenha)
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, $"senha deve ter ao menos {TamanhoMinimoSenha} caracteres");
        if (string.IsNullOrWhiteSpace(dados.Nome))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, "nome e obrigatorio");
        if (string.IsNullOrWhiteSpace(dados.ChavePix))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, "chavePix e obrigatoria");

        var cpf = Cpf.Normalizar(dados.Cpf);
        if (cpf is null)
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.CpfInvalido, "CPF invalido");

        if (!MaiorDeIdade(dados.DataNascimento, agora))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.MenorDeIdade, $"cadastro permitido apenas para maiores de {IdadeMinima} anos");

        if (!dados.AceiteRegulamento)
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.RegulamentoNaoAceito, "e obrigatorio aceitar o regulamento");

        var login = Usuario.NormalizarLogin(dados.Login);
        if (Conflito(login, cpf) is { } conflito)
            return conflito;

        var usuario = CriarUsuario(login, dados.Senha, Perfil.Cliente, agora);
        var perfil = new PerfilCliente(
            usuario.Id, Guid.NewGuid(), dados.Nome.Trim(), cpf, dados.DataNascimento, dados.ChavePix.Trim(), agora);

        _db.Usuarios.Add(usuario);
        _db.PerfisCliente.Add(perfil);
        try
        {
            _db.SaveChanges();
        }
        catch (DbUpdateException)
        {
            // Corrida: outro cadastro com o mesmo login/CPF gravou entre a checagem e o SaveChanges.
            // O indice unico barrou; descarta o que ficou pendurado e responde como duplicado.
            _db.ChangeTracker.Clear();
            if (Conflito(login, cpf) is { } corrida)
                return corrida;
            throw;
        }

        return ResultadoCadastro.Ok(new UsuarioCriado(usuario.Id, usuario.Login, usuario.Perfil, perfil.ClientId, usuario.CriadoEm));
    }

    /// <summary>
    /// Conta de GERENTE criada por um Admin (quem chama garante o perfil Admin): e-mail como login e senha inicial,
    /// hasheada como a do cliente. Recusa e-mail invalido, senha curta e login ja usado (qualquer perfil).
    /// </summary>
    public ResultadoCadastro CadastrarGerente(string? email, string? senha, DateTimeOffset agora)
    {
        if (string.IsNullOrWhiteSpace(email) || !EmailValido(email))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, "e-mail inválido");
        if (string.IsNullOrEmpty(senha) || senha.Length < TamanhoMinimoSenha)
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, $"senha deve ter ao menos {TamanhoMinimoSenha} caracteres");

        var login = Usuario.NormalizarLogin(email);
        if (_db.Usuarios.Any(x => x.Login == login))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.LoginEmUso, "e-mail já cadastrado");

        var usuario = CriarUsuario(login, senha, Perfil.Gerente, agora);
        _db.Usuarios.Add(usuario);
        try
        {
            _db.SaveChanges();
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            if (_db.Usuarios.Any(x => x.Login == login))
                return ResultadoCadastro.Recusado(MotivoRecusaCadastro.LoginEmUso, "e-mail já cadastrado");
            throw;
        }
        return ResultadoCadastro.Ok(new UsuarioCriado(usuario.Id, usuario.Login, usuario.Perfil, null, usuario.CriadoEm));
    }

    /// <summary>Gerentes cadastrados (para o Admin), do mais antigo ao mais novo.</summary>
    public IReadOnlyList<Usuario> Gerentes()
        => _db.Usuarios.AsNoTracking().Where(u => u.Perfil == Perfil.Gerente).OrderBy(u => u.CriadoEm).ThenBy(u => u.Login).ToList();

    /// <summary>Cria o Usuario com a senha hasheada (sem gravar). Usado tambem na semente de dev.</summary>
    public Usuario CriarUsuario(string loginNormalizado, string senha, Perfil perfil, DateTimeOffset agora)
    {
        var usuario = new Usuario(loginNormalizado, senhaHash: "", perfil, agora);
        usuario.TrocarHash(_hasher.HashPassword(usuario, senha));
        return usuario;
    }

    /// <summary>Maioridade na data civil de Brasilia: completou 18 anos ate hoje (inclusive).</summary>
    public static bool MaiorDeIdade(DateOnly nascimento, DateTimeOffset agora)
    {
        var hoje = DateOnly.FromDateTime(agora.ToOffset(OffsetBrasilia).DateTime);
        return nascimento.AddYears(IdadeMinima) <= hoje;
    }

    private ResultadoCadastro? Conflito(string login, string cpf)
    {
        if (_db.Usuarios.Any(x => x.Login == login))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.LoginEmUso, "login ja cadastrado");
        if (_db.PerfisCliente.Any(x => x.Cpf == cpf))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.CpfEmUso, "CPF ja cadastrado");
        return null;
    }

    internal static bool EmailValido(string login)
    {
        var texto = login.Trim();
        return texto.Length <= 254
            && MailAddress.TryCreate(texto, out var endereco)
            && endereco.Address == texto
            && endereco.Host.Contains('.');
    }
}
