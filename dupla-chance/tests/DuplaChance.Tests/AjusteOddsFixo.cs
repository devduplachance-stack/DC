using DuplaChance.BackOffice;
using DuplaChance.Shared.Contracts;

namespace DuplaChance.Tests;

/// <summary>Fator global de teste, sem banco: a mesma regra (FatorOdds.Aplicar) com o fator na mao.</summary>
internal sealed class AjusteOddsFixo : IAjusteOddsPort
{
    private decimal _fator;

    /// <summary>Mudar o fator dispara Alterado, como o FatorOddsVigente.</summary>
    public decimal Fator
    {
        get => _fator;
        set
        {
            var mudou = _fator != value;
            _fator = value;
            if (mudou) Alterado?.Invoke();
        }
    }

    public decimal Ajustar(decimal oddBase) => FatorOdds.Aplicar(oddBase, Fator);

    public event Action? Alterado;
}
