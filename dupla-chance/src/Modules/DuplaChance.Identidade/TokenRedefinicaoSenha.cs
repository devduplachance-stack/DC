using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace DuplaChance.Identidade;

/// <summary>
/// Token de redefinicao de senha ("esqueci minha senha"): uso unico, com validade curta. So o hash (SHA-256 hex)
/// fica no banco; o token em claro vai apenas no link do e-mail. Quem ler o banco nao consegue redefinir senhas.
/// </summary>
public sealed class TokenRedefinicaoSenha
{
    /// <summary>Bytes aleatorios do token (256 bits): em base64url, 43 caracteres.</summary>
    private const int BytesToken = 32;

    private TokenRedefinicaoSenha() { } // EF

    private TokenRedefinicaoSenha(Guid usuarioId, string tokenHash, DateTimeOffset criadoEm, DateTimeOffset expiraEm)
    {
        Id = Guid.NewGuid();
        UsuarioId = usuarioId;
        TokenHash = tokenHash;
        CriadoEm = criadoEm;
        ExpiraEm = expiraEm;
    }

    public Guid Id { get; private set; }
    public Guid UsuarioId { get; private set; }

    /// <summary>SHA-256 (hex, 64 caracteres) do token em claro.</summary>
    public string TokenHash { get; private set; } = null!;

    public DateTimeOffset CriadoEm { get; private set; }
    public DateTimeOffset ExpiraEm { get; private set; }

    /// <summary>Quando foi usado (ou invalidado por outro pedido/uso). Preenchido: nao vale de novo.</summary>
    public DateTimeOffset? UsadoEm { get; private set; }

    internal bool Expirado(DateTimeOffset agora) => agora >= ExpiraEm;

    internal void MarcarUsado(DateTimeOffset agora) => UsadoEm ??= agora;

    /// <summary>Gera um token novo: devolve o valor em claro (para o link) e a entidade com o hash.</summary>
    internal static (string EmClaro, TokenRedefinicaoSenha Entidade) Gerar(Guid usuarioId, DateTimeOffset agora, TimeSpan validade)
    {
        var emClaro = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(BytesToken));
        return (emClaro, new TokenRedefinicaoSenha(usuarioId, CalcularHash(emClaro), agora, agora + validade));
    }

    /// <summary>Hash do token como chegou (sem espacos nas pontas). Token vazio: null.</summary>
    internal static string? HashDe(string? token)
        => string.IsNullOrWhiteSpace(token) ? null : CalcularHash(token.Trim());

    private static string CalcularHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
