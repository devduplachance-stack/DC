namespace DuplaChance.Identidade;

/// <summary>Perfil de acesso do usuario. Gravado como inteiro: nunca renumerar.</summary>
public enum Perfil { Admin = 1, Gerente = 2, Cliente = 3 }

/// <summary>
/// Credencial de acesso. O Login e o e-mail, sempre normalizado (sem espacos, minusculo) antes de
/// gravar ou comparar, entao o indice unico tambem vale sem diferenciar maiusculas.
/// </summary>
public sealed class Usuario
{
    private Usuario() { } // EF

    public Usuario(string login, string senhaHash, Perfil perfil, DateTimeOffset criadoEm)
    {
        Id = Guid.NewGuid();
        Login = login;
        SenhaHash = senhaHash;
        Perfil = perfil;
        CriadoEm = criadoEm;
    }

    public Guid Id { get; private set; }
    public string Login { get; private set; } = null!;
    public string SenhaHash { get; private set; } = null!;
    public Perfil Perfil { get; private set; }
    public DateTimeOffset CriadoEm { get; private set; }

    /// <summary>Usado quando o PasswordHasher pede rehash (algoritmo/iteracoes mais novos).</summary>
    internal void TrocarHash(string novoHash) => SenhaHash = novoHash;

    public static string NormalizarLogin(string login) => login.Trim().ToLowerInvariant();
}

/// <summary>
/// Dados do cliente (so existe para Perfil.Cliente), 1:1 com o Usuario. O ClientId e o mesmo
/// identificador que a Carteira usa para a conta do cliente.
/// </summary>
public sealed class PerfilCliente
{
    private PerfilCliente() { } // EF

    public PerfilCliente(
        Guid usuarioId, Guid clientId, string nome, string cpf, DateOnly dataNascimento,
        string chavePix, DateTimeOffset aceiteRegulamentoEm)
    {
        UsuarioId = usuarioId;
        ClientId = clientId;
        Nome = nome;
        Cpf = cpf;
        DataNascimento = dataNascimento;
        ChavePix = chavePix;
        AceiteRegulamentoEm = aceiteRegulamentoEm;
    }

    public Guid UsuarioId { get; private set; }
    public Guid ClientId { get; private set; }
    public string Nome { get; private set; } = null!;
    /// <summary>So os 11 digitos, sem pontuacao.</summary>
    public string Cpf { get; private set; } = null!;
    public DateOnly DataNascimento { get; private set; }
    public string ChavePix { get; private set; } = null!;
    public DateTimeOffset AceiteRegulamentoEm { get; private set; }
}
