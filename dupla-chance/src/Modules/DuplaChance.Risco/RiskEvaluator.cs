using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Options;

namespace DuplaChance.Risco;

/// <summary>
/// Aplica os limites do bilhete. Acima de um limite duro (odd total, valor ou premio): Recusar.
/// Dentro do limite, mas acima da faixa de descarrego (FracaoDescarrego do limite): Descarregar.
/// O resto: Aceitar.
/// Semana 3-4: somar a exposicao acumulada por resultado (hoje so os limites do bilhete).
/// </summary>
public sealed class RiskEvaluator : IRiskEvaluator
{
    private readonly ParametrosRisco _p;
    public RiskEvaluator(IOptions<ParametrosRisco> p) => _p = p.Value;

    public RiskDecision Avaliar(BetContext c)
    {
        var valor = c.Aposta.Valor.Amount;
        var premio = valor * c.OddTotal;

        // Limites duros.
        if (c.OddTotal > _p.OddMaximaCasa)
            return RiskDecision.Recusar($"odd total {c.OddTotal:0.00} acima da máxima da casa ({_p.OddMaximaCasa:0.00})");
        if (valor > _p.ValorMaximoPorAposta)
            return RiskDecision.Recusar($"valor {valor:0.00} acima do máximo por aposta ({_p.ValorMaximoPorAposta:0.00})");
        if (premio > _p.PremioMaximoPorBilhete)
            return RiskDecision.Recusar($"prêmio possível {premio:0.00} acima do máximo por bilhete ({_p.PremioMaximoPorBilhete:0.00})");

        // Faixa aceitavel-mas-arriscada: perto de algum limite.
        var f = _p.FracaoDescarrego;
        if (c.OddTotal > _p.OddMaximaCasa * f)
            return RiskDecision.Descarregar($"odd total {c.OddTotal:0.00} perto da máxima da casa");
        if (valor > _p.ValorMaximoPorAposta * f)
            return RiskDecision.Descarregar($"valor {valor:0.00} perto do máximo por aposta");
        if (premio > _p.PremioMaximoPorBilhete * f)
            return RiskDecision.Descarregar($"prêmio possível {premio:0.00} perto do máximo por bilhete");

        return RiskDecision.Aceitar();
    }
}
