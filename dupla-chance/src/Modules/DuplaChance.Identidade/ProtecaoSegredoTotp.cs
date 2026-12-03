using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace DuplaChance.Identidade;

/// <summary>
/// Cifra o segredo TOTP antes de gravar e decifra na hora de conferir/gerar o codigo (ASP.NET Core
/// Data Protection). No banco, a coluna TotpSegredo so guarda o texto cifrado.
///
/// CHAVES: com Postgres (Banco:EmMemoria = false) ficam no proprio banco da Identidade (tabela
/// data_protection_keys, ver IdentidadeModule): sobrevivem a redeploy e valem para todas as instancias.
/// Chave perdida = segredos ja gravados nao decifram, e todo mundo com 2FA fica sem conseguir passar o
/// codigo (so o reset do admin resolve); por isso a tabela nunca deve ser apagada sem o resto do banco.
/// Em dev InMemory, as chaves ficam no local padrao do ambiente: o banco some a cada reinicio de qualquer
/// forma.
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
