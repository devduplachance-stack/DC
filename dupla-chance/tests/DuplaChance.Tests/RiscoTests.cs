using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Exemplo do padrao: tabela de casos -> resultado esperado. A apuracao de cada mercado
// (Semana 4) sera testada assim, ANTES de implementar o codigo do mercado.
// Politica unica (padrao): odd por selecao 500, odd combinada 1000, valor 2500, retorno (teto de pagamento) 50000,
// descarrego a 80% de qualquer um.
public class RiscoTests
{
    private static RiskEvaluator Evaluator(ParametrosRisco? p = null)
        => new(Options.Create(p ?? new ParametrosRisco()));

    private static BetContext Ctx(decimal valor, decimal oddTotal) => new(
        new BetSlipInput(new ClientId(Guid.NewGuid()), BetType.Simples,
            new List<BetSelectionInput>(), new Money(valor), "req-teste"),
        oddTotal);

    private static BetContext Ctx(BetType tipo, decimal valor, decimal oddTotal, params decimal[] odds) => new(
        new BetSlipInput(new ClientId(Guid.NewGuid()), tipo, new List<BetSelectionInput>(), new Money(valor), "req-teste"),
        oddTotal, odds.Length == 0 ? null : odds);

    [Theory]
    [InlineData(100, 5.0, RiskOutcome.Aceitar)]        // dentro dos limites
    [InlineData(2000, 2.0, RiskOutcome.Aceitar)]       // exatamente 80% do valor maximo: ainda aceita
    [InlineData(100, 15.0, RiskOutcome.Aceitar)]       // placar exato ~15: nao e mais cortado (antes: odd max 20 x 80% = descarrego)
    // Limites duros: recusa.
    [InlineData(10, 178.0, RiskOutcome.Aceitar)]       // placar exato 0-4 (~178) do modelo: dentro do cap de 500
    [InlineData(10, 500.0, RiskOutcome.Descarregar)]   // no cap exato nao recusa (a tela so desabilita acima dele)
    [InlineData(10, 501.0, RiskOutcome.Recusar)]       // odd da selecao acima de 500
    [InlineData(3000, 2.0, RiskOutcome.Recusar)]       // valor acima de 2500
    [InlineData(2400, 25.0, RiskOutcome.Recusar)]      // retorno 60000, acima do teto de 50000
    [InlineData(2500, 2.0, RiskOutcome.Descarregar)]   // no limite exato nao recusa: cai no descarrego
    // Faixa de descarrego: acima de 80% de algum limite, sem passar dele.
    [InlineData(10, 450.0, RiskOutcome.Descarregar)]   // odd acima de 400 (80% do cap)
    [InlineData(2200, 2.0, RiskOutcome.Descarregar)]   // valor acima de 2000
    [InlineData(1500, 30.0, RiskOutcome.Descarregar)]  // retorno 45000, acima de 40000
    public void Avalia_limites(decimal valor, decimal odd, RiskOutcome esperado)
    {
        var decisao = Evaluator().Avaliar(Ctx(valor, (decimal)odd));
        decisao.Resultado.Should().Be(esperado);
    }

    [Fact]
    public void Multipla_odd_por_selecao_e_odd_combinada_sao_limites_separados()
    {
        // 3 selecoes de 9 = 729: cada uma bem abaixo de 500, combinada abaixo de 800 -> aceita (antes: barrada por odd total > 20).
        Evaluator().Avaliar(Ctx(BetType.Multipla, 10m, 729m, 9m, 9m, 9m)).Resultado.Should().Be(RiskOutcome.Aceitar);
        Evaluator().Avaliar(Ctx(BetType.Multipla, 10m, 900m, 10m, 10m, 9m)).Resultado.Should().Be(RiskOutcome.Descarregar);
        var teto = Evaluator().Avaliar(Ctx(BetType.Multipla, 1m, 1200m, 12m, 10m, 10m));
        teto.Resultado.Should().Be(RiskOutcome.Recusar);
        teto.Motivo.Should().Contain("teto de pagamento (1000)");
        var sel = Evaluator().Avaliar(Ctx(BetType.Multipla, 1m, 751.5m, 501m, 1.5m));
        sel.Resultado.Should().Be(RiskOutcome.Recusar);
        sel.Motivo.Should().Contain("máxima por seleção (500)");
    }

    [Fact]
    public void Teto_de_pagamento_e_o_controle_efetivo_com_os_limites_default()
    {
        // Sem afrouxar nada: o retorno acima de 50000 e barrado PELO TETO (mensagem com o valor maximo).
        var d = Evaluator().Avaliar(Ctx(BetType.Multipla, 1000m, 60m, 6m, 10m));
        d.Resultado.Should().Be(RiskOutcome.Recusar);
        d.Motivo.Should().Contain("teto de pagamento").And.Contain("aposte no máximo 833.33");
        // Criar Aposta (bloco: odd combinada, sem odd por selecao) idem.
        Evaluator().Avaliar(Ctx(BetType.CriarAposta, 10m, 1500m)).Motivo.Should().Contain("teto de pagamento (1000)");
    }
}
