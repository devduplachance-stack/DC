namespace DuplaChance.Risco;

/// <summary>
/// Parametros configuraveis pelo Administrador (nunca fixos no codigo).
/// Semana 2: persistir e editar via back-office. Aqui ficam os defaults.
/// </summary>
public sealed class ParametrosRisco
{
    public decimal OddMaximaCasa { get; set; } = 20m;        // odd total do bilhete
    public decimal ValorMaximoPorAposta { get; set; } = 2500m;
    public decimal PremioMaximoPorBilhete { get; set; } = 25000m;
    public decimal ExposicaoMaximaPorResultado { get; set; } = 5000m;

    /// <summary>
    /// Faixa de descarrego: fracao do limite duro a partir da qual a aposta ainda e aceita, mas
    /// vai para a mesa de risco. 0.8 = acima de 80% de qualquer um dos tres limites.
    /// </summary>
    public decimal FracaoDescarrego { get; set; } = 0.8m;
    public int AtrasoAceiteAoVivoSegundos { get; set; } = 5;
}
