using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>
/// Porta de odds para o resto do sistema, lida do price book. O nucleo nunca sabe de onde o
/// preco veio: trocar de feed nao muda esta classe.
/// </summary>
public sealed class PriceBookOddsPort : IOddsIngestionPort
{
    private readonly PriceBook _book;
    public PriceBookOddsPort(PriceBook book) => _book = book;

    /// <summary>Null quando a selecao nao tem preco: a aceitacao recusa como "seleção indisponível".</summary>
    public Price? ObterPrecoAtual(SelectionId selecao) => _book.ObterPreco(selecao);

    public bool MercadoAberto(MarketId mercado) => _book.MercadoAberto(mercado);

    public SelectionLink? ObterVinculo(SelectionId selecao) => _book.ObterVinculo(selecao);
}
