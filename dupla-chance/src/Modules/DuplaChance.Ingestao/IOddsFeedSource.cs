namespace DuplaChance.Ingestao;

/// <summary>
/// Fonte de odds (feed). Traduz o formato do provedor para o modelo canonico do Shared.
/// Trocar de provedor = registrar outra implementacao; o price book e a porta nao mudam.
/// </summary>
public interface IOddsFeedSource
{
    /// <summary>Nome da fonte, para status e log.</summary>
    string Nome { get; }

    /// <summary>Busca o catalogo e os precos vigentes.</summary>
    Task<LoteOdds> BuscarAsync(CancellationToken ct = default);

    /// <summary>
    /// O lote traz o retrato COMPLETO de cada jogo que contem (ex.: odds-api.io pre-jogo): mercado pre-jogo de um jogo
    /// presente que nao veio parou de ser cotado e sai do book (PriceBook.Reconciliar). Padrao false: so inclui/atualiza.
    /// </summary>
    bool LoteCompletoPorJogo => false;
}
