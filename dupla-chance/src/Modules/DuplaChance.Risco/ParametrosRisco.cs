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
    public int AtrasoAceiteAoVivoSegundos { get; set; } = 5;
}
