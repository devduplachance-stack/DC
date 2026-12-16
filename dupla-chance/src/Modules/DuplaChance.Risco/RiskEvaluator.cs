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

        // Teto de pagamento (absoluto): a mensagem diz o que cabe.
        if (c.OddTotal > _p.TetoOddCombinada)
            return RiskDecision.Recusar(
                $"odd combinada {c.OddTotal:0.00} acima do teto de pagamento ({_p.TetoOddCombinada:0.##}): remova seleções");
        if (premio > _p.TetoRetornoPorBilhete)
            return RiskDecision.Recusar(
                $"retorno possível {premio:0.00} acima do teto de pagamento ({_p.TetoRetornoPorBilhete:0.00} por bilhete): "
                + $"aposte no máximo {ValorMaximoNoTeto(c.OddTotal):0.00}");

        // Limites duros.
        // Sem as odds por selecao (quem chama nao informou): a simples e a propria selecao; combinada nao checa.
        var maiorSelecao = c.OddsPorSelecao is { Count: > 0 } odds ? odds.Max()
            : c.Aposta.Tipo == BetType.Simples ? c.OddTotal : (decimal?)null;
        if (maiorSelecao > _p.OddMaximaPorSelecao)
            return RiskDecision.Recusar($"odd {maiorSelecao:0.00} de uma seleção acima da máxima por seleção ({_p.OddMaximaPorSelecao:0.##})");
        if (valor > _p.ValorMaximoPorAposta)
            return RiskDecision.Recusar($"valor {valor:0.00} acima do máximo por aposta ({_p.ValorMaximoPorAposta:0.00})");

        // Faixa aceitavel-mas-arriscada: perto de algum limite.
        var f = _p.FracaoDescarrego;
        if (maiorSelecao > _p.OddMaximaPorSelecao * f)
            return RiskDecision.Descarregar($"odd {maiorSelecao:0.00} de uma seleção perto da máxima por seleção");
        if (c.OddTotal > _p.TetoOddCombinada * f)
            return RiskDecision.Descarregar($"odd total {c.OddTotal:0.00} perto do teto da odd combinada");
        if (valor > _p.ValorMaximoPorAposta * f)
            return RiskDecision.Descarregar($"valor {valor:0.00} perto do máximo por aposta");
        if (premio > _p.TetoRetornoPorBilhete * f)
            return RiskDecision.Descarregar($"retorno possível {premio:0.00} perto do teto de pagamento");

        return RiskDecision.Aceitar();
    }

    /// <summary>Maior valor (centavos para baixo) cujo retorno cabe no teto de pagamento.</summary>
    public decimal ValorMaximoNoTeto(decimal oddTotal)
        => oddTotal <= 0m ? 0m : Math.Floor(_p.TetoRetornoPorBilhete / oddTotal * 100m) / 100m;
}
