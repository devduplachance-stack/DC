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

    // ---- 2FA (TOTP) ----

    /// <summary>
    /// Segredo TOTP CIFRADO (Data Protection; o base32 em claro nunca vai para o banco). Preenchido no
    /// "iniciar"; so vale no login depois de confirmado. Para usar: ProtecaoSegredoTotp.Revelar.
    /// </summary>
    public string? TotpSegredo { get; private set; }

    /// <summary>2FA ativo: o login exige o codigo TOTP depois da senha.</summary>
    public bool TotpAtivo { get; private set; }

    /// <summary>Ultimo passo de 30s ja usado: o mesmo codigo (ou um anterior) nao vale de novo.</summary>
    public long? TotpUltimoPasso { get; private set; }

    /// <summary>Codigos de 2FA errados seguidos (TOTP e recuperacao somados). Zera no sucesso e ao bloquear.</summary>
    public int TotpFalhas { get; private set; }

    /// <summary>Bloqueio do 2FA por excesso de tentativas: ate quando nenhum codigo e aceito.</summary>
    public DateTimeOffset? TotpBloqueadoAte { get; private set; }

    internal bool SegundoFatorBloqueado(DateTimeOffset agora) => TotpBloqueadoAte is { } ate && agora < ate;

    internal void ZerarFalhasSegundoFator()
    {
        TotpFalhas = 0;
        TotpBloqueadoAte = null;
    }

    /// <summary>Conta uma falha; na maxima, bloqueia ate agora + cooldown e recomeca a contagem.</summary>
    internal void RegistrarFalhaSegundoFator(DateTimeOffset agora, int maximo, TimeSpan cooldown)
    {
        TotpFalhas++;
        if (TotpFalhas < maximo)
            return;
        TotpBloqueadoAte = agora + cooldown;
        TotpFalhas = 0;
    }

    /// <summary>Guarda um segredo novo, pendente ate confirmar. Com 2FA ja ativo: erro (nao troca o segredo em uso).</summary>
    internal void IniciarTotp(string segredoClaro, ProtecaoSegredoTotp protecao)
    {
        if (TotpAtivo)
            throw new InvalidOperationException("O 2FA ja esta ativo.");
        TotpSegredo = protecao.Proteger(segredoClaro);
        TotpUltimoPasso = null;
    }

    /// <summary>Ativa o 2FA (o codigo do segredo pendente foi conferido).</summary>
    internal void AtivarTotp() => TotpAtivo = true;

    /// <summary>Desliga o 2FA e apaga o segredo (os codigos de recuperacao sao apagados por quem chama).</summary>
    internal void DesativarTotp()
    {
        TotpAtivo = false;
        TotpSegredo = null;
        TotpUltimoPasso = null;
        ZerarFalhasSegundoFator();
    }

    /// <summary>
    /// Confere o codigo contra o segredo e impede reuso: so aceita um passo posterior ao ultimo
    /// usado. Valido: registra o passo. Sem segredo, codigo invalido ou ja usado: false.
    /// </summary>
    internal bool UsarCodigoTotp(string? codigo, DateTimeOffset agora, ProtecaoSegredoTotp protecao)
    {
        // Segredo que nao decifra (chave perdida) conta como codigo invalido.
        if (protecao.Revelar(TotpSegredo) is not { } segredo || CodigoTotp.Verificar(segredo, codigo, agora) is not { } passo)
            return false;
        if (TotpUltimoPasso is { } ultimo && passo <= ultimo)
            return false;
        TotpUltimoPasso = passo;
        return true;
    }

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
