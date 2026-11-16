using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Options;

namespace DuplaChance.Risco;

/// <summary>
/// Aplica os limites. Acima de qualquer um deles a aposta NAO e recusada: vai para descarrego.
/// Semana 3-4: somar a exposicao acumulada por resultado (hoje so os limites do bilhete).
/// </summary>
public sealed class RiskEvaluator : IRiskEvaluator
{
    private readonly ParametrosRisco _p;
    public RiskEvaluator(IOptions<ParametrosRisco> p) => _p = p.Value;

    public RiskDecision Avaliar(BetContext c)
    {
        if (c.OddTotal > _p.OddMaximaCasa)
            return RiskDecision.Descarregar($"Odd total {c.OddTotal:0.00} acima de {_p.OddMaximaCasa:0.00}");

        if (c.Aposta.Valor.Amount > _p.ValorMaximoPorAposta)
            return RiskDecision.Descarregar($"Valor {c.Aposta.Valor} acima do maximo por aposta");

        var premio = c.Aposta.Valor.Amount * c.OddTotal;
        if (premio > _p.PremioMaximoPorBilhete)
            return RiskDecision.Descarregar($"Premio possivel {premio:0.00} acima do maximo por bilhete");

        return RiskDecision.Aceitar();
    }
}
