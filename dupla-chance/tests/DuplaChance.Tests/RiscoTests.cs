using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Exemplo do padrao: tabela de casos -> resultado esperado. A apuracao de cada mercado
// (Semana 4) sera testada assim, ANTES de implementar o codigo do mercado.
// Parametros padrao: odd maxima 20, valor maximo 2500, premio maximo 25000, descarrego a 80%.
public class RiscoTests
{
    private static RiskEvaluator Evaluator(ParametrosRisco? p = null)
        => new(Options.Create(p ?? new ParametrosRisco()));

    private static BetContext Ctx(decimal valor, decimal oddTotal) => new(
        new BetSlipInput(new ClientId(Guid.NewGuid()), BetType.Simples,
            new List<BetSelectionInput>(), new Money(valor), "req-teste"),
        oddTotal);

    [Theory]
    [InlineData(100, 5.0, RiskOutcome.Aceitar)]        // dentro dos limites
    [InlineData(2000, 2.0, RiskOutcome.Aceitar)]       // exatamente 80% do valor maximo: ainda aceita
    // Limites duros: recusa.
    [InlineData(100, 25.0, RiskOutcome.Recusar)]       // odd total acima de 20
    [InlineData(3000, 2.0, RiskOutcome.Recusar)]       // valor acima de 2500
    [InlineData(1500, 18.0, RiskOutcome.Recusar)]      // premio 27000, acima de 25000
    [InlineData(2500, 2.0, RiskOutcome.Descarregar)]   // no limite exato nao recusa: cai no descarrego
    // Faixa de descarrego: acima de 80% de algum limite, sem passar dele.
    [InlineData(100, 17.0, RiskOutcome.Descarregar)]   // odd acima de 16
    [InlineData(2200, 2.0, RiskOutcome.Descarregar)]   // valor acima de 2000
    [InlineData(1500, 14.0, RiskOutcome.Descarregar)]  // premio 21000, acima de 20000
    public void Avalia_limites(decimal valor, decimal odd, RiskOutcome esperado)
    {
        var decisao = Evaluator().Avaliar(Ctx(valor, (decimal)odd));
        decisao.Resultado.Should().Be(esperado);
    }
}
