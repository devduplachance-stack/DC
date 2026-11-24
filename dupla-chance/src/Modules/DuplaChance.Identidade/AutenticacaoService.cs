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

public sealed record TokenEmitido(string Token, DateTimeOffset ExpiraEm, Guid UsuarioId, Perfil Perfil, Guid? ClientId);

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

    public AutenticacaoService(
        IdentidadeDbContext db, IOptions<OpcoesJwt> jwt, TimeProvider? relogio = null, IPasswordHasher<Usuario>? hasher = null)
    {
        _db = db;
        _jwt = jwt.Value;
        _relogio = relogio ?? TimeProvider.System;
        _hasher = hasher ?? new PasswordHasher<Usuario>();
    }

    /// <summary>Confere login e senha. Valido: devolve o token. Invalido (qualquer motivo): null.</summary>
    public TokenEmitido? Autenticar(string login, string senha)
    {
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(senha))
            return null;

        var normalizado = Usuario.NormalizarLogin(login);
        var usuario = _db.Usuarios.SingleOrDefault(x => x.Login == normalizado);
        if (usuario is null)
        {
            _hasher.VerifyHashedPassword(null!, HashFantasma, senha);
            return null;
        }

        var verificacao = _hasher.VerifyHashedPassword(usuario, usuario.SenhaHash, senha);
        if (verificacao == PasswordVerificationResult.Failed)
            return null;
        if (verificacao == PasswordVerificationResult.SuccessRehashNeeded)
        {
            usuario.TrocarHash(_hasher.HashPassword(usuario, senha));
            _db.SaveChanges();
        }

        Guid? clientId = usuario.Perfil == Perfil.Cliente
            ? _db.PerfisCliente.Where(x => x.UsuarioId == usuario.Id).Select(x => (Guid?)x.ClientId).SingleOrDefault()
            : null;

        return Emitir(usuario, clientId);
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

        return new TokenEmitido(token, expira, usuario.Id, usuario.Perfil, clientId);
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
