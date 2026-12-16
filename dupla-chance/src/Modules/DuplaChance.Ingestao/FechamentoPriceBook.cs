using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>
/// Fechamento do CLV pelo PriceBook (ultimo preco pre-jogo com prob. justa antes do inicio): leitura por selecao
/// (fallback da liquidacao) e captura dos jogos ja iniciados (o Orquestrador persiste no banco).
/// </summary>
public sealed class FechamentoPriceBook : IFechamentoPort, ICapturaFechamentoPort
{
    private readonly PriceBook _book;
    public FechamentoPriceBook(PriceBook book) => _book = book;
    public decimal? ProbabilidadeJustaDeFechamento(SelectionId selecao) => _book.ProbabilidadeJustaDeFechamento(selecao);
    public IReadOnlyList<FechamentoSelecao> FechamentosDeJogosIniciados(DateTimeOffset agora) => _book.FechamentosDeJogosIniciados(agora);
}
