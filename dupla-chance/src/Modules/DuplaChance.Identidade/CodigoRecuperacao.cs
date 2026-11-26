using System.Security.Cryptography;
using System.Text;

namespace DuplaChance.Identidade;

/// <summary>
/// Codigo de recuperacao do 2FA (para quem perdeu o app autenticador): uso unico. So o hash fica
/// no banco; o codigo em claro e mostrado ao usuario uma unica vez, quando o conjunto e gerado.
/// </summary>
public sealed class CodigoRecuperacao
{
    /// <summary>Quantos codigos cada conjunto tem.</summary>
    public const int QuantidadePorConjunto = 10;

    // 31 simbolos unicos, sem os ambiguos (0/O, 1/I/L): 10 caracteres = ~50 bits por codigo.
    private const string Alfabeto = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
    private const int Tamanho = 10;

    private CodigoRecuperacao() { } // EF

    private CodigoRecuperacao(Guid usuarioId, string hash, DateTimeOffset criadoEm)
    {
        UsuarioId = usuarioId;
        Hash = hash;
        CriadoEm = criadoEm;
    }

    public long Id { get; private set; }
    public Guid UsuarioId { get; private set; }
    /// <summary>SHA-256 (hex) do codigo normalizado.</summary>
    public string Hash { get; private set; } = null!;
    public DateTimeOffset CriadoEm { get; private set; }
    /// <summary>Quando foi usado no login. Usado: nao vale de novo.</summary>
    public DateTimeOffset? UsadoEm { get; private set; }

    internal void MarcarUsado(DateTimeOffset agora) => UsadoEm = agora;

    /// <summary>Gera um conjunto novo: devolve os codigos em claro (formato XXXXX-XXXXX) e as entidades com os hashes.</summary>
    internal static (IReadOnlyList<string> EmClaro, IReadOnlyList<CodigoRecuperacao> Entidades) GerarConjunto(
        Guid usuarioId, DateTimeOffset agora)
    {
        var emClaro = new List<string>(QuantidadePorConjunto);
        var entidades = new List<CodigoRecuperacao>(QuantidadePorConjunto);
        for (var i = 0; i < QuantidadePorConjunto; i++)
        {
            var bruto = RandomNumberGenerator.GetString(Alfabeto, Tamanho);
            emClaro.Add($"{bruto[..5]}-{bruto[5..]}");
            entidades.Add(new CodigoRecuperacao(usuarioId, CalcularHash(bruto), agora));
        }
        return (emClaro, entidades);
    }

    /// <summary>Sem espacos nem hifens, em maiusculas: "abcde-fghjk" e "ABCDEFGHJK" sao o mesmo codigo.</summary>
    internal static string? Normalizar(string? codigo)
    {
        var limpo = new string((codigo ?? "").Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();
        return limpo.Length == Tamanho && limpo.All(c => Alfabeto.Contains(c)) ? limpo : null;
    }

    internal static string CalcularHash(string normalizado)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizado)));

    /// <summary>Compara em tempo constante (nao vaza por tempo quantos caracteres bateram).</summary>
    internal bool Confere(string hash)
        => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash), Encoding.ASCII.GetBytes(hash));
}
