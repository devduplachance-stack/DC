using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace DuplaChance.Identidade;

/// <summary>
/// Cifra o segredo TOTP antes de gravar e decifra na hora de conferir/gerar o codigo (ASP.NET Core
/// Data Protection). No banco, a coluna TotpSegredo so guarda o texto cifrado.
///
/// PRODUCAO: as chaves do Data Protection precisam de um store persistente e compartilhado entre as
/// instancias (arquivo em volume, banco, Azure Key Vault...), configurado explicitamente. Sem isso, o
/// local das chaves depende do ambiente: no perfil do usuario (Windows/Linux com perfil) ou so na
/// memoria (container sem volume). Chave perdida (reinicio de container, outra instancia) = segredos
/// ja gravados nao decifram, e todo mundo com 2FA fica sem conseguir passar o codigo (so o reset do
/// admin resolve). Fica para o endurecimento de producao. Em dev esta ok: o banco InMemory some a
/// cada reinicio de qualquer forma.
/// </summary>
public sealed class ProtecaoSegredoTotp
{
    /// <summary>Proposito do protetor: isola estas chaves de outros usos do Data Protection. Nunca mudar.</summary>
    public const string Proposito = "DuplaChance.Identidade.TotpSegredo.v1";

    /// <summary>
    /// Instancia com chaves so em memoria, compartilhada no processo. Usada apenas quando o servico e
    /// criado sem injecao de dependencia (testes); na API vem sempre a do container.
    /// </summary>
    public static readonly ProtecaoSegredoTotp EmMemoria = new(new EphemeralDataProtectionProvider());

    private readonly IDataProtector _protetor;

    public ProtecaoSegredoTotp(IDataProtectionProvider provedor) => _protetor = provedor.CreateProtector(Proposito);

    public string Proteger(string segredoClaro) => _protetor.Protect(segredoClaro);

    /// <summary>Segredo em claro, ou null se o texto nao decifra (chave perdida, valor corrompido): o codigo e tratado como invalido.</summary>
    public string? Revelar(string? segredoCifrado)
    {
        if (string.IsNullOrEmpty(segredoCifrado))
            return null;
        try
        {
            return _protetor.Unprotect(segredoCifrado);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
