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

    /// <summary>
    /// Carimbo de seguranca: vai no token (claim "cv") e e conferido em toda requisicao autenticada. Sobe a cada troca
    /// de senha, entao os tokens emitidos antes deixam de valer (sessao comprometida nao sobrevive ao reset).
    /// </summary>
    public int VersaoCredencial { get; private set; }

    /// <summary>Senha nova escolhida pelo usuario (reset por e-mail): troca o hash e revoga os tokens emitidos.</summary>
    internal void RedefinirSenha(string novoHash)
    {
        SenhaHash = novoHash;
        VersaoCredencial++;
    }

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
        string chavePix, DateTimeOffset aceiteRegulamentoEm, string? celular = null, Endereco? endereco = null)
    {
        Celular = celular;
        EnderecoCep = endereco?.Cep;
        EnderecoRua = endereco?.Rua;
        EnderecoNumero = endereco?.Numero;
        EnderecoComplemento = endereco?.Complemento;
        EnderecoBairro = endereco?.Bairro;
        EnderecoCidade = endereco?.Cidade;
        EnderecoUf = endereco?.Uf;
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

    // Contato e endereco: obrigatorios no cadastro novo; null em quem se cadastrou antes de existirem (colunas nullable).
    /// <summary>So os 11 digitos (DDD + 9 + 8).</summary>
    public string? Celular { get; private set; }
    /// <summary>So os 8 digitos.</summary>
    public string? EnderecoCep { get; private set; }
    public string? EnderecoRua { get; private set; }
    public string? EnderecoNumero { get; private set; }
    public string? EnderecoComplemento { get; private set; }
    public string? EnderecoBairro { get; private set; }
    public string? EnderecoCidade { get; private set; }
    /// <summary>Sigla da UF ("SP").</summary>
    public string? EnderecoUf { get; private set; }

    /// <summary>Endereco completo, ou null (cadastro antigo, sem endereco).</summary>
    public Endereco? Endereco => EnderecoCep is null
        ? null
        : new Endereco(EnderecoCep, EnderecoRua!, EnderecoNumero!, EnderecoComplemento, EnderecoBairro!, EnderecoCidade!, EnderecoUf!);
}
