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
}
