using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Exemplo do padrao: tabela de casos -> resultado esperado. A apuracao de cada mercado
// (Semana 4) sera testada assim, ANTES de implementar o codigo do mercado.
public class RiscoTests
{
    private static RiskEvaluator Evaluator(ParametrosRisco? p = null)
        => new(Options.Create(p ?? new ParametrosRisco()));

    private static BetContext Ctx(decimal valor, decimal oddTotal) => new(
        new BetSlipInput(new ClientId(Guid.NewGuid()), BetType.Simples,
            new List<BetSelectionInput>(), new Money(valor)),
        oddTotal);

    [Theory]
    [InlineData(100, 5.0, RiskOutcome.Aceitar)]        // dentro dos limites
    [InlineData(100, 25.0, RiskOutcome.Descarregar)]   // odd total acima de 20
    [InlineData(3000, 2.0, RiskOutcome.Descarregar)]   // valor acima de 2500
    public void Avalia_limites(decimal valor, decimal odd, RiskOutcome esperado)
    {
        var decisao = Evaluator().Avaliar(Ctx(valor, (decimal)odd));
        decisao.Resultado.Should().Be(esperado);
    }
}
