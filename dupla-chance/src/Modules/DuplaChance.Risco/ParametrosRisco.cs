namespace DuplaChance.Risco;

/// <summary>
/// Parametros configuraveis pelo Administrador (nunca fixos no codigo).
/// Semana 2: persistir e editar via back-office. Aqui ficam os defaults.
/// </summary>
public sealed class ParametrosRisco
{
    /// <summary>
    /// Odd maxima de UMA selecao avulsa (a odd da casa). Combinadas (multipla, bloco same-game) ficam no
    /// TetoOddCombinada. (Substitui o antigo OddMaximaCasa, que limitava a odd TOTAL em 20.)
    /// </summary>
    public decimal OddMaximaPorSelecao { get; set; } = 500m;
    public decimal ValorMaximoPorAposta { get; set; } = 2500m;
    public decimal ExposicaoMaximaPorResultado { get; set; } = 5000m;

    /// <summary>
    /// TETO DE PAGAMENTO (absoluto, antes de qualquer outra regra; nunca vai para a mesa de risco): retorno maximo
    /// de um bilhete (valor x odd total), em creditos. Vale para simples, multipla, Criar aposta e bilhete de pernas.
    /// FONTE UNICA do limite de pagamento (o antigo PremioMaximoPorBilhete foi unificado aqui).
    /// </summary>
    public decimal TetoRetornoPorBilhete { get; set; } = 50000m;

    /// <summary>Teto absoluto da odd combinada de um bilhete (produto das pernas / odd do combo).</summary>
    public decimal TetoOddCombinada { get; set; } = 1000m;

    /// <summary>
    /// Faixa de descarrego: fracao do limite duro a partir da qual a aposta ainda e aceita, mas
    /// vai para a mesa de risco. 0.8 = acima de 80% de qualquer limite (odd por selecao, odd combinada, valor, retorno).
    /// </summary>
    public decimal FracaoDescarrego { get; set; } = 0.8m;
    public int AtrasoAceiteAoVivoSegundos { get; set; } = 5;
}
