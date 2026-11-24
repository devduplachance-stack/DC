namespace DuplaChance.Identidade;

/// <summary>Validacao de CPF: formato (11 digitos, com ou sem pontuacao) e os dois digitos verificadores.</summary>
public static class Cpf
{
    /// <summary>
    /// Devolve so os 11 digitos se o CPF for valido; null caso contrario. Aceita "123.456.789-09"
    /// ou "12345678909". Sequencias repetidas (000.000.000-00, 111...) passam no calculo mas sao invalidas.
    /// </summary>
    public static string? Normalizar(string? entrada)
    {
        if (string.IsNullOrWhiteSpace(entrada))
            return null;

        var texto = entrada.Trim();
        // Formato: so digitos, ou a mascara exata 000.000.000-00.
        var mascarado = texto.Length == 14 && texto[3] == '.' && texto[7] == '.' && texto[11] == '-';
        var digitos = mascarado ? texto.Replace(".", "").Replace("-", "") : texto;
        if (digitos.Length != 11 || !digitos.All(char.IsAsciiDigit))
            return null;
        if (digitos.All(d => d == digitos[0]))
            return null;

        return DigitoVerificador(digitos, 9) == digitos[9] - '0'
            && DigitoVerificador(digitos, 10) == digitos[10] - '0'
            ? digitos
            : null;
    }

    public static bool Valido(string? entrada) => Normalizar(entrada) is not null;

    // Soma ponderada dos "quantos" primeiros digitos (pesos quantos+1 .. 2); resto < 2 vira 0.
    private static int DigitoVerificador(string digitos, int quantos)
    {
        var soma = 0;
        for (var i = 0; i < quantos; i++)
            soma += (digitos[i] - '0') * (quantos + 1 - i);
        var resto = soma % 11;
        return resto < 2 ? 0 : 11 - resto;
    }
}
