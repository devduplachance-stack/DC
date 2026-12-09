using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>
/// Porta de odds para o resto do sistema, lida do price book. O nucleo nunca sabe de onde o
/// preco veio: trocar de feed nao muda esta classe.
/// <para>
/// O book guarda a odd BASE (a do feed); esta classe devolve a odd OFERTADA, ja com o fator global do
/// admin (<see cref="IAjusteOddsPort"/>). <see cref="Ofertar"/> e a fonte unica: a aceitacao (via
/// <see cref="ObterPrecoAtual"/>) e GET /api/ingestao/precos passam por ele, entao o que o cliente ve e
/// o que a aceitacao confere sempre batem.
/// </para>
/// </summary>
public sealed class PriceBookOddsPort : IOddsIngestionPort
{
    private readonly PriceBook _book;
    private readonly IAjusteOddsPort _ajuste;

    public PriceBookOddsPort(PriceBook book, IAjusteOddsPort ajuste)
    {
        _book = book;
        _ajuste = ajuste;
    }

    /// <summary>Null quando a selecao nao tem preco: a aceitacao recusa como "seleção indisponível".</summary>
    public Price? ObterPrecoAtual(SelectionId selecao) => Ofertar(_book.ObterPreco(selecao));

    public bool MercadoAberto(MarketId mercado) => _book.MercadoAberto(mercado);

    public SelectionLink? ObterVinculo(SelectionId selecao) => _book.ObterVinculo(selecao);

    /// <summary>Preco do book com a odd ofertada (fator global aplicado). Estado, versao e data seguem os do book.</summary>
    public Price? Ofertar(Price? precoBase)
        => precoBase is null ? null : precoBase with { Odd = _ajuste.Ajustar(precoBase.Odd) };
}
