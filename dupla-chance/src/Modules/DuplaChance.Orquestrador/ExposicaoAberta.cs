using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Orquestrador;

/// <summary>Totais dos bilhetes abertos agora.</summary>
public sealed record TotaisExposicao(int Bilhetes, decimal Stake, decimal PremioPotencial);

/// <summary>
/// Exposicao aberta da casa, calculada num lugar so (relatorio semanal, trilho de apostas populares).
/// <para><b>Por selecao</b> (liability se ela vencer): soma, nos bilhetes ABERTOS que contem a selecao, de
/// PremioPotencial - Valor (o que a casa paga alem do stake recebido). Conservador: numa multipla, supoe que as outras
/// pernas tambem vencem, e nao abate os stakes das outras selecoes do mesmo mercado.</para>
/// Leitura do banco: chamar so em calculo periodico/agendado, nunca por request.
/// </summary>
public static class ExposicaoAberta
{
    public static TotaisExposicao Totais(OrquestradorDbContext db)
    {
        var abertos = db.Bilhetes.AsNoTracking()
            .Where(b => b.Status == StatusBilhete.Aberto)
            .Select(b => new { b.Valor, b.PremioPotencial })
            .ToList();
        return new TotaisExposicao(abertos.Count, abertos.Sum(b => b.Valor), abertos.Sum(b => b.PremioPotencial));
    }

    /// <summary>SelectionId -> liability da casa se a selecao vencer (so selecoes com bilhete aberto).</summary>
    public static IReadOnlyDictionary<string, decimal> PorSelecao(OrquestradorDbContext db)
    {
        var pernas = db.Bilhetes.AsNoTracking()
            .Where(b => b.Status == StatusBilhete.Aberto)
            .SelectMany(b => b.Selecoes.Select(s => new { b.Id, s.SelectionId, Liability = b.PremioPotencial - b.Valor }))
            .ToList();
        return pernas
            .GroupBy(p => p.SelectionId)
            // Um bilhete conta uma vez por selecao (mesma selecao repetida num bloco nao dobra).
            .ToDictionary(g => g.Key, g => g.DistinctBy(p => p.Id).Sum(p => p.Liability), StringComparer.Ordinal);
    }
}
