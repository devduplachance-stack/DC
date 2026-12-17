using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Tests;

/// <summary>
/// Feed de odds falso: precos, vinculos e mercados fechados definidos pelo teste.
/// Sem jogo/mercado explicitos, cada selecao ganha mercado e jogo proprios
/// ("mkt-&lt;selecao&gt;" e "jogo-&lt;selecao&gt;"), entao selecoes diferentes sao de jogos diferentes.
/// </summary>
internal sealed class FeedFalso : IOddsIngestionPort
{
    private readonly Dictionary<SelectionId, Price> _precos = new();
    private readonly Dictionary<SelectionId, SelectionLink> _vinculos = new();
    private readonly HashSet<MarketId> _fechados = new();

    public void Definir(
        string selecao, decimal odd, PriceState estado = PriceState.Open, long versao = 1,
        string? mercado = null, string? jogo = null, DateTimeOffset? inicio = null, decimal? probJusta = null)
    {
        var id = new SelectionId(selecao);
        _precos[id] = new Price(id, odd, estado, versao, DateTimeOffset.UtcNow, probJusta);
        if (mercado is not null || jogo is not null || inicio is not null || !_vinculos.ContainsKey(id))
            _vinculos[id] = new SelectionLink(
                id, new MarketId(mercado ?? MercadoPadrao(selecao)), new FixtureId(jogo ?? JogoPadrao(selecao)), inicio);
    }

    public static string MercadoPadrao(string selecao) => $"mkt-{selecao}";
    public static string JogoPadrao(string selecao) => $"jogo-{selecao}";

    public bool Tem(string selecao) => _precos.ContainsKey(new SelectionId(selecao));
    public void Remover(string selecao) => _precos.Remove(new SelectionId(selecao));
    public void Esquecer(string selecao)
    {
        _precos.Remove(new SelectionId(selecao));
        _vinculos.Remove(new SelectionId(selecao));
    }
    public void FecharMercado(string mercado) => _fechados.Add(new MarketId(mercado));

    public Price? ObterPrecoAtual(SelectionId selecao) => _precos.GetValueOrDefault(selecao);
    public bool MercadoAberto(MarketId mercado) => !_fechados.Contains(mercado);
    public SelectionLink? ObterVinculo(SelectionId selecao) => _vinculos.GetValueOrDefault(selecao);
}
