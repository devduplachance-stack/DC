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

    /// <summary>
    /// Prob. justa atual: a publicada com o preco; sem ela (feed que repassa so a odd), o de-vig proporcional do proprio
    /// mercado nas odds BASE (todas as selecoes abertas). Null sem preco aberto, mercado fechado ou incompleto.
    /// </summary>
    public decimal? ProbabilidadeJustaAtual(SelectionId selecao)
    {
        if (_book.ObterPreco(selecao) is not { Estado: PriceState.Open } preco || preco.Odd <= 1m) return null;
        if (preco.ProbabilidadeJusta is > 0m and < 1m) return preco.ProbabilidadeJusta;
        if (_book.ObterVinculo(selecao) is not { } v || !_book.MercadoAberto(v.MarketId)) return null;
        var mercado = _book.ObterJogo(v.FixtureId)?.Mercados.FirstOrDefault(m => m.Mercado.Id == v.MarketId);
        if (mercado is null || mercado.Selecoes.Count < 2) return null;
        var soma = 0m;
        foreach (var s in mercado.Selecoes)
        {
            if (s.Preco is not { Estado: PriceState.Open } p || p.Odd <= 1m) return null;
            soma += 1m / p.Odd;
        }
        return soma > 0m ? Math.Round(1m / preco.Odd / soma, 6) : null;
    }

    /// <summary>Preco do book com a odd ofertada (fator global aplicado). Estado, versao e data seguem os do book.</summary>
    public Price? Ofertar(Price? precoBase)
        => precoBase is null ? null : precoBase with { Odd = _ajuste.Ajustar(precoBase.Odd) };
}
