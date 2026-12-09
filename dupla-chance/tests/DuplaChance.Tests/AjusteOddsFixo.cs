using DuplaChance.BackOffice;
using DuplaChance.Shared.Contracts;

namespace DuplaChance.Tests;

/// <summary>Fator global de teste, sem banco: a mesma regra (FatorOdds.Aplicar) com o fator na mao.</summary>
internal sealed class AjusteOddsFixo : IAjusteOddsPort
{
    public decimal Fator { get; set; }
    public decimal Ajustar(decimal oddBase) => FatorOdds.Aplicar(oddBase, Fator);
}
