using System.Security.Claims;
using System.Text;
using DuplaChance.Seguranca;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DuplaChance.Identidade;

/// <summary>
/// Configuracao do JWT (secao "Jwt"). Em dev, os valores vem do appsettings.Development.json.
/// Em producao a Chave NUNCA fica em arquivo versionado: vem de secret (variavel de ambiente
/// Jwt__Chave, cofre de segredos etc.).
/// </summary>
public sealed class OpcoesJwt
{
    public const string Secao = "Jwt";

    public string Emissor { get; set; } = "";
    public string Audiencia { get; set; } = "";
    /// <summary>Chave simetrica (HS256). Minimo de 32 bytes em UTF-8.</summary>
    public string Chave { get; set; } = "";
    public int ValidadeMinutos { get; set; } = 60;

    internal SymmetricSecurityKey ChaveDeAssinatura() => new(Encoding.UTF8.GetBytes(Chave));
}

/// <summary>
/// Token emitido. DeveAtivarDoisFatores: Admin sem 2FA ativo (o 2FA e obrigatorio para Admin): o
/// token sai mesmo assim, e o front leva o admin para ativar.
/// </summary>
public sealed record TokenEmitido(
    string Token, DateTimeOffset ExpiraEm, Guid UsuarioId, Perfil Perfil, Guid? ClientId, bool DeveAtivarDoisFatores = false);

public enum FalhaLogin
{
    /// <summary>E-mail ou senha errados (resposta generica: nao revela qual, nem se ha 2FA).</summary>
    CredenciaisInvalidas,
    /// <summary>Senha certa, mas o usuario tem 2FA e o codigo TOTP faltou.</summary>
    CodigoObrigatorio,
    /// <summary>Senha certa, 2FA ativo e o codigo veio invalido, expirado ou ja usado.</summary>
    CodigoInvalido,
    /// <summary>Senha certa, mas o 2FA esta bloqueado por excesso de tentativas (nem conferiu o codigo).</summary>
    Bloqueado,
}

/// <summary>Resultado do login: o token, ou por que nao.</summary>
/// <summary>Resultado do login: o token, ou por que nao. Mensagem: so no Bloqueado ("tente novamente em X").</summary>
public sealed record ResultadoLogin(TokenEmitido? Token, FalhaLogin? Falha, string? Mensagem = null)
{
    public bool Sucesso => Token is not null;
    internal static ResultadoLogin Ok(TokenEmitido t) => new(t, null);
    internal static ResultadoLogin Falhou(FalhaLogin f, string? mensagem = null) => new(null, f, mensagem);
}

public sealed class AutenticacaoService
{
    private readonly IdentidadeDbContext _db;
    private readonly IPasswordHasher<Usuario> _hasher;
    private readonly OpcoesJwt _jwt;
    private readonly TimeProvider _relogio;

    // Hash de uma senha qualquer: quando o login nao existe, ainda assim roda uma verificacao,
    // para o tempo de resposta nao revelar quais e-mails estao cadastrados.
    private static readonly string HashFantasma =
        new PasswordHasher<Usuario>().HashPassword(null!, Guid.NewGuid().ToString());

    private readonly ProtecaoSegredoTotp _protecao;

    public AutenticacaoService(
        IdentidadeDbContext db, IOptions<OpcoesJwt> jwt, TimeProvider? relogio = null, IPasswordHasher<Usuario>? hasher = null,
        ProtecaoSegredoTotp? protecao = null)
    {
        _db = db;
        _jwt = jwt.Value;
        _relogio = relogio ?? TimeProvider.System;
        _hasher = hasher ?? new PasswordHasher<Usuario>();
        _protecao = protecao ?? ProtecaoSegredoTotp.EmMemoria;
    }

    /// <summary>
    /// Confere login e senha e, se o usuario tem 2FA ativo, o codigo TOTP. A senha e conferida
    /// PRIMEIRO: com e-mail ou senha errados a falha e sempre a generica (CredenciaisInvalidas),
    /// mesmo que o codigo tambem falte; so quem acertou a senha fica sabendo que precisa do 2FA.
    /// </summary>
    public ResultadoLogin Autenticar(string login, string senha, string? codigo = null)
    {
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(senha))
            return ResultadoLogin.Falhou(FalhaLogin.CredenciaisInvalidas);

        var normalizado = Usuario.NormalizarLogin(login);
        var usuario = _db.Usuarios.SingleOrDefault(x => x.Login == normalizado);
        if (usuario is null)
        {
            _hasher.VerifyHashedPassword(null!, HashFantasma, senha);
            return ResultadoLogin.Falhou(FalhaLogin.CredenciaisInvalidas);
        }

        var verificacao = _hasher.VerifyHashedPassword(usuario, usuario.SenhaHash, senha);
        if (verificacao == PasswordVerificationResult.Failed)
            return ResultadoLogin.Falhou(FalhaLogin.CredenciaisInvalidas);
        if (verificacao == PasswordVerificationResult.SuccessRehashNeeded)
        {
            usuario.TrocarHash(_hasher.HashPassword(usuario, senha));
            _db.SaveChanges();
        }

        if (usuario.TotpAtivo)
        {
            // O campo codigo aceita o TOTP ou um codigo de recuperacao. Bloqueado por tentativas:
            // recusa sem conferir. Faltar o codigo nao conta como falha.
            var agora = _relogio.GetUtcNow();
            if (usuario.SegundoFatorBloqueado(agora))
                return ResultadoLogin.Falhou(FalhaLogin.Bloqueado, SegundoFator.MensagemBloqueio(usuario, agora));
            if (string.IsNullOrWhiteSpace(codigo))
                return ResultadoLogin.Falhou(FalhaLogin.CodigoObrigatorio);

            switch (SegundoFator.Verificar(_db, usuario, codigo, agora, aceitarRecuperacao: true, _protecao))
            {
                case ResultadoSegundoFator.Bloqueado:
                    return ResultadoLogin.Falhou(FalhaLogin.Bloqueado, SegundoFator.MensagemBloqueio(usuario, agora));
                case ResultadoSegundoFator.Invalido:
                    // Esta falha pode ter sido a que bloqueou: avisa ja, para o usuario nao insistir.
                    return usuario.SegundoFatorBloqueado(agora)
                        ? ResultadoLogin.Falhou(FalhaLogin.Bloqueado, SegundoFator.MensagemBloqueio(usuario, agora))
                        : ResultadoLogin.Falhou(FalhaLogin.CodigoInvalido);
            }
        }

        Guid? clientId = usuario.Perfil == Perfil.Cliente
            ? _db.PerfisCliente.Where(x => x.UsuarioId == usuario.Id).Select(x => (Guid?)x.ClientId).SingleOrDefault()
            : null;

        return ResultadoLogin.Ok(Emitir(usuario, clientId));
    }

    private TokenEmitido Emitir(Usuario usuario, Guid? clientId)
    {
        var agora = _relogio.GetUtcNow();
        var expira = agora.AddMinutes(_jwt.ValidadeMinutos);

        var claims = new Dictionary<string, object>
        {
            [ClaimsDuplaChance.Sub] = usuario.Id.ToString(),
            [ClaimsDuplaChance.Email] = usuario.Login, // so para exibir (o front mostra "logado como")
            [ClaimsDuplaChance.Perfil] = usuario.Perfil.ToString(),
            [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
        };
        if (clientId is { } c)
            claims[ClaimsDuplaChance.ClientId] = c.ToString();

        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _jwt.Emissor,
            Audience = _jwt.Audiencia,
            Claims = claims,
            IssuedAt = agora.UtcDateTime,
            NotBefore = agora.UtcDateTime,
            Expires = expira.UtcDateTime,
            SigningCredentials = new SigningCredentials(_jwt.ChaveDeAssinatura(), SecurityAlgorithms.HmacSha256),
        });

        return new TokenEmitido(token, expira, usuario.Id, usuario.Perfil, clientId,
            DeveAtivarDoisFatores: usuario.Perfil == Perfil.Admin && !usuario.TotpAtivo);
    }

    /// <summary>Parametros de validacao: os mesmos que o JwtBearer da API usa (emissor, audiencia, chave, validade).</summary>
    public static TokenValidationParameters ParametrosDeValidacao(OpcoesJwt jwt) => new()
    {
        ValidateIssuer = true,
        ValidIssuer = jwt.Emissor,
        ValidateAudience = true,
        ValidAudience = jwt.Audiencia,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = jwt.ChaveDeAssinatura(),
        ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = ClaimsDuplaChance.Sub,
        RoleClaimType = ClaimsDuplaChance.Perfil,
    };
}
