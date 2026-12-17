namespace DuplaChance.Shared.Contracts;

/// <summary>
/// Codigos estaveis do corpo de erro da API ({ codigo, motivo }), comuns a todos os modulos, para o front mapear numa
/// frase sua sem depender do texto. Cada modulo pode ter codigos proprios mais especificos (ex.: a Identidade usa o
/// MotivoRecusaCadastro: CpfInvalido, MenorDeIdade, CpfEmUso...). Lista so cresce.
/// </summary>
public static class CodigosErro
{
    /// <summary>400: pedido invalido (campo faltando, formato errado, regra de entrada).</summary>
    public const string RequisicaoInvalida = "RequisicaoInvalida";
    /// <summary>404: o recurso nao existe (ou nao e de quem pediu).</summary>
    public const string NaoEncontrado = "NaoEncontrado";
    /// <summary>409: o estado atual nao permite a operacao (transicao invalida, ja feito).</summary>
    public const string Conflito = "Conflito";
    /// <summary>429: limite de tentativas/apostas por tempo.</summary>
    public const string MuitasTentativas = "MuitasTentativas";
}
