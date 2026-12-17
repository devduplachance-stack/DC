namespace DuplaChance.Identidade;

// Contato e endereco do cliente no cadastro: celular, CEP, UF e chave Pix. Regras do servidor (fonte da verdade); o
// front repete as mesmas para dar o feedback antes de enviar.

/// <summary>Celular brasileiro: DDD valido + 9 + 8 digitos (11 no total). Aceita mascara e +55.</summary>
public static class Celular
{
    /// <summary>DDDs em uso no Brasil (Anatel).</summary>
    public static readonly IReadOnlySet<int> Ddds = new HashSet<int>
    {
        11, 12, 13, 14, 15, 16, 17, 18, 19, 21, 22, 24, 27, 28, 31, 32, 33, 34, 35, 37, 38,
        41, 42, 43, 44, 45, 46, 47, 48, 49, 51, 53, 54, 55, 61, 62, 63, 64, 65, 66, 67, 68, 69,
        71, 73, 74, 75, 77, 79, 81, 82, 83, 84, 85, 86, 87, 88, 89, 91, 92, 93, 94, 95, 96, 97, 98, 99,
    };

    /// <summary>
    /// So os 11 digitos se for celular valido; senao null. "(11) 91234-5678", "11912345678", "+55 11 91234-5678".
    /// Letras ou outros simbolos: invalido (nada de "11 9abc...").
    /// </summary>
    public static string? Normalizar(string? entrada)
    {
        if (string.IsNullOrWhiteSpace(entrada)) return null;
        var texto = entrada.Trim();
        if (texto.Any(c => !char.IsAsciiDigit(c) && c is not (' ' or '(' or ')' or '-' or '+' or '.'))) return null;
        var digitos = new string(texto.Where(char.IsAsciiDigit).ToArray());
        if (texto.StartsWith('+'))
        {
            if (!digitos.StartsWith("55", StringComparison.Ordinal)) return null;
            digitos = digitos[2..];
        }
        if (digitos.Length != 11 || digitos[2] != '9') return null;
        return Ddds.Contains(int.Parse(digitos[..2])) ? digitos : null;
    }

    public static bool Valido(string? entrada) => Normalizar(entrada) is not null;
}

/// <summary>CEP: 8 digitos, com ou sem a mascara 00000-000.</summary>
public static class Cep
{
    public static string? Normalizar(string? entrada)
    {
        if (string.IsNullOrWhiteSpace(entrada)) return null;
        var texto = entrada.Trim();
        var digitos = texto.Length == 9 && texto[5] == '-' ? texto.Remove(5, 1) : texto;
        if (digitos.Length != 8 || !digitos.All(char.IsAsciiDigit) || digitos == "00000000") return null;
        return digitos;
    }
}

/// <summary>Unidades da federacao (sigla).</summary>
public static class Uf
{
    public static readonly IReadOnlySet<string> Siglas = new HashSet<string>(StringComparer.Ordinal)
    {
        "AC", "AL", "AP", "AM", "BA", "CE", "DF", "ES", "GO", "MA", "MT", "MS", "MG", "PA",
        "PB", "PR", "PE", "PI", "RJ", "RN", "RS", "RO", "RR", "SC", "SP", "SE", "TO",
    };

    /// <summary>Sigla em maiusculas se valida ("sp" -> "SP"); senao null.</summary>
    public static string? Normalizar(string? entrada)
    {
        var s = entrada?.Trim().ToUpperInvariant();
        return s is not null && Siglas.Contains(s) ? s : null;
    }
}

public enum TipoChavePix { Cpf, Cnpj, Email, Celular, Aleatoria }

/// <summary>
/// Formato da chave Pix: CPF, CNPJ (com ou sem mascara, digitos verificadores), e-mail, celular (DDD + 9 + 8 digitos,
/// com ou sem +55) ou chave aleatoria (UUID). Um numero de 11 digitos vale se for CPF valido OU celular valido.
/// </summary>
public static class ChavePix
{
    public const int TamanhoMaximo = 140;

    public static TipoChavePix? Tipo(string? entrada)
    {
        if (string.IsNullOrWhiteSpace(entrada)) return null;
        var c = entrada.Trim();
        if (c.Length > TamanhoMaximo) return null;
        if (Guid.TryParseExact(c, "D", out _)) return TipoChavePix.Aleatoria;
        if (c.Contains('@')) return CadastroService.EmailValido(c) ? TipoChavePix.Email : null;
        var soNumerico = c.All(x => char.IsAsciiDigit(x) || x is '.' or '-' or '/');
        if (soNumerico && Identidade.Cpf.Normalizar(c) is not null) return TipoChavePix.Cpf;
        if (soNumerico && CnpjValido(c)) return TipoChavePix.Cnpj;
        if (Celular.Normalizar(c) is not null) return TipoChavePix.Celular;
        return null;
    }

    public static bool Valida(string? entrada) => Tipo(entrada) is not null;

    /// <summary>CNPJ: 14 digitos (mascara 00.000.000/0000-00 opcional), nao todos iguais, DVs conferem.</summary>
    public static bool CnpjValido(string entrada)
    {
        var d = new string(entrada.Where(char.IsAsciiDigit).ToArray());
        if (d.Length != 14 || d.All(x => x == d[0])) return false;
        int Dv(int n)
        {
            int[] pesos = n == 12 ? [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2] : [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
            var resto = Enumerable.Range(0, n).Sum(i => (d[i] - '0') * pesos[i]) % 11;
            return resto < 2 ? 0 : 11 - resto;
        }
        return Dv(12) == d[12] - '0' && Dv(13) == d[13] - '0';
    }
}

/// <summary>Endereco como chega no cadastro (corpo do POST). Tudo opcional aqui; a validacao diz o que falta.</summary>
public sealed record EnderecoCadastro(
    string? Cep,
    string? Rua,
    string? Numero,
    string? Complemento,
    string? Bairro,
    string? Cidade,
    string? Estado);

/// <summary>Endereco validado e normalizado (CEP so digitos, UF em maiusculas, sem espacos nas pontas).</summary>
public sealed record Endereco(string Cep, string Rua, string Numero, string? Complemento, string Bairro, string Cidade, string Uf)
{
    public const int TamanhoRua = 200;
    public const int TamanhoNumero = 20;
    public const int TamanhoComplemento = 100;
    public const int TamanhoBairro = 100;
    public const int TamanhoCidade = 100;
}
