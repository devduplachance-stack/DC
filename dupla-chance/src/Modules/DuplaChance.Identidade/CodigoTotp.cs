using OtpNet;

namespace DuplaChance.Identidade;

/// <summary>
/// TOTP (RFC 6238) do 2FA: codigo de 6 digitos que muda a cada 30s, gerado pelo app autenticador
/// a partir de um segredo compartilhado (base32). Aceita 1 passo de folga para cada lado (relogio
/// do celular adiantado/atrasado ate ~30s).
/// </summary>
public static class CodigoTotp
{
    public const int Digitos = 6;
    public const int PassoSegundos = 30;
    public const string Emissor = "DuplaChance";

    private static readonly VerificationWindow Janela = new(previous: 1, future: 1);

    /// <summary>Segredo novo: 20 bytes aleatorios (160 bits, o recomendado pela RFC 4226) em base32.</summary>
    public static string NovoSegredo() => Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));

    /// <summary>URI otpauth:// para o QR code do app autenticador.</summary>
    public static string UriOtpAuth(string login, string segredo)
    {
        var rotulo = Uri.EscapeDataString($"{Emissor}:{login}");
        return $"otpauth://totp/{rotulo}?secret={segredo}&issuer={Uri.EscapeDataString(Emissor)}" +
               $"&algorithm=SHA1&digits={Digitos}&period={PassoSegundos}";
    }

    /// <summary>Codigo valido no instante dado (so para dev/testes: em producao quem gera e o app).</summary>
    public static string Gerar(string segredo, DateTimeOffset agora)
        => NovoTotp(segredo).ComputeTotp(agora.UtcDateTime);

    /// <summary>
    /// Confere o codigo no instante dado, com a folga de 1 passo. Valido: devolve o numero do passo
    /// (para impedir reuso do mesmo codigo). Invalido, mal formado ou segredo invalido: null.
    /// </summary>
    public static long? Verificar(string segredo, string? codigo, DateTimeOffset agora)
    {
        var limpo = codigo?.Replace(" ", "").Trim();
        if (limpo is not { Length: Digitos } || !limpo.All(char.IsAsciiDigit))
            return null;
        try
        {
            return NovoTotp(segredo).VerifyTotp(agora.UtcDateTime, limpo, out var passo, Janela) ? passo : null;
        }
        catch (ArgumentException)
        {
            return null; // segredo corrompido no banco: trata como codigo invalido, nunca derruba o login
        }
    }

    private static Totp NovoTotp(string segredo)
        => new(Base32Encoding.ToBytes(segredo), step: PassoSegundos, mode: OtpHashMode.Sha1, totpSize: Digitos);
}
