using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>Lote vindo de um feed: o catalogo (jogos, mercados, selecoes) e os precos vigentes.</summary>
public sealed record LoteOdds(
    IReadOnlyList<Fixture> Jogos,
    IReadOnlyList<Market> Mercados,
    IReadOnlyList<Selection> Selecoes,
    IReadOnlyList<Price> Precos);

public sealed record SelecaoNoBook(Selection Selecao, Price? Preco);
public sealed record MercadoNoBook(Market Mercado, bool Aberto, IReadOnlyList<SelecaoNoBook> Selecoes);
public sealed record JogoNoBook(Fixture Jogo, IReadOnlyList<MercadoNoBook> Mercados);

/// <summary>
/// Price book em memoria: o preco vigente de cada selecao e o estado de cada mercado.
/// Singleton e thread-safe (toda leitura e escrita passa pela mesma trava; as operacoes sao curtas).
/// Regra de ouro: na duvida, indisponivel. Mercado que nao esta no book esta fechado; selecao
/// sem preco nao tem preco; preco de mercado fechado sai como Suspended.
/// Jogo cujo inicio ja chegou fecha os mercados na hora da leitura (pelo relogio do app), mesmo que o
/// feed ainda diga "agendado": nao depende do proximo ciclo do feed, vale para qualquer fonte.
/// </summary>
public sealed class PriceBook
{
    private readonly TimeProvider _relogio;
    private readonly object _trava = new();
    private readonly Dictionary<FixtureId, Fixture> _jogos = new();
    private readonly Dictionary<MarketId, Market> _mercados = new();
    private readonly Dictionary<SelectionId, Selection> _selecoes = new();
    private readonly Dictionary<SelectionId, Price> _precos = new();

    // Posicao em que cada mercado/selecao apareceu pela primeira vez num lote: a listagem segue a
    // ordem do feed (Resultado final, Dupla chance...; Casa/Empate/Fora, Sim antes de Nao), nao a
    // alfabetica dos ids. Lotes seguintes so de preco nao reordenam; itens novos entram no fim.
    private readonly Dictionary<MarketId, int> _ordemMercados = new();
    private readonly Dictionary<SelectionId, int> _ordemSelecoes = new();

    public PriceBook(TimeProvider relogio) => _relogio = relogio;

    public DateTimeOffset? UltimaAtualizacao { get; private set; }

    /// <summary>Preco vigente da selecao, ou null se nao ha. Com o mercado fechado, sai Suspended.</summary>
    public Price? ObterPreco(SelectionId selecao)
    {
        lock (_trava)
        {
            if (!_precos.TryGetValue(selecao, out var preco))
                return null;

            var mercadoAberto = _selecoes.TryGetValue(selecao, out var s) && MercadoAbertoSemTrava(s.MarketId);
            return mercadoAberto || preco.Estado != PriceState.Open
                ? preco
                : preco with { Estado = PriceState.Suspended };
        }
    }

    /// <summary>Mercado e jogo da selecao, ou null se a selecao (ou o mercado dela) nao esta no book.</summary>
    public SelectionLink? ObterVinculo(SelectionId selecao)
    {
        lock (_trava)
        {
            if (!_selecoes.TryGetValue(selecao, out var s) || !_mercados.TryGetValue(s.MarketId, out var m))
                return null;
            return new SelectionLink(s.Id, m.Id, m.FixtureId, _jogos.GetValueOrDefault(m.FixtureId)?.Inicio);
        }
    }

    /// <summary>Aberto = o mercado esta no book, esta Open e o jogo ainda nao comecou nem foi encerrado.</summary>
    public bool MercadoAberto(MarketId mercado)
    {
        lock (_trava)
            return MercadoAbertoSemTrava(mercado);
    }

    /// <summary>
    /// Aplica um lote (inclui ou substitui por chave). Preco com versao mais antiga que a do book e
    /// ignorado, para um lote atrasado nao desfazer um preco mais novo. Devolve quantos precos entraram.
    /// </summary>
    public int Atualizar(LoteOdds lote, DateTimeOffset agora)
    {
        lock (_trava)
        {
            foreach (var j in lote.Jogos) _jogos[j.Id] = j;
            foreach (var m in lote.Mercados)
            {
                _mercados[m.Id] = m;
                _ordemMercados.TryAdd(m.Id, _ordemMercados.Count);
            }
            foreach (var s in lote.Selecoes)
            {
                _selecoes[s.Id] = s;
                _ordemSelecoes.TryAdd(s.Id, _ordemSelecoes.Count);
            }

            var aplicados = 0;
            foreach (var p in lote.Precos)
            {
                if (_precos.TryGetValue(p.SelectionId, out var atual) && p.Version < atual.Version)
                    continue;
                _precos[p.SelectionId] = p;
                aplicados++;
            }

            UltimaAtualizacao = agora;
            return aplicados;
        }
    }

    /// <summary>
    /// Troca o book inteiro pelo lote (troca de fonte: simulado -> real ou vice-versa), para nao
    /// misturar jogos de fontes diferentes. Devolve quantos precos entraram.
    /// </summary>
    public int Substituir(LoteOdds lote, DateTimeOffset agora)
    {
        lock (_trava)
        {
            _jogos.Clear();
            _mercados.Clear();
            _selecoes.Clear();
            _precos.Clear();
            _ordemMercados.Clear();
            _ordemSelecoes.Clear();
            return Atualizar(lote, agora);
        }
    }

    /// <summary>
    /// Copia do book inteiro, jogo -> mercado -> selecao, para listar. Jogos por data de inicio;
    /// mercados e selecoes na ordem em que o feed os mandou.
    /// </summary>
    public IReadOnlyList<JogoNoBook> Listar()
    {
        lock (_trava)
        {
            return _jogos.Values
                .OrderBy(j => j.Inicio).ThenBy(j => j.Id.Value)
                .Select(j => new JogoNoBook(j, _mercados.Values
                    .Where(m => m.FixtureId == j.Id)
                    .OrderBy(m => _ordemMercados[m.Id])
                    .Select(m => new MercadoNoBook(m, MercadoAbertoSemTrava(m.Id), _selecoes.Values
                        .Where(s => s.MarketId == m.Id)
                        .OrderBy(s => _ordemSelecoes[s.Id])
                        .Select(s => new SelecaoNoBook(s, _precos.GetValueOrDefault(s.Id)))
                        .ToList()))
                    .ToList()))
                .ToList();
        }
    }

    public (int Jogos, int Mercados, int Precos) Contagem()
    {
        lock (_trava)
            return (_jogos.Count, _mercados.Count, _precos.Count);
    }

    private bool MercadoAbertoSemTrava(MarketId mercado)
    {
        if (!_mercados.TryGetValue(mercado, out var m) || m.Estado != PriceState.Open)
            return false;

        // Jogo encerrado, adiado, abandonado ou suspenso fecha os mercados dele. E jogo cujo inicio ja
        // chegou tambem, mesmo "agendado" no feed: sem isso, entre dois ciclos do feed, a odd pre-jogo
        // seguiria aberta com a bola rolando.
        return _jogos.TryGetValue(m.FixtureId, out var j)
               && j.Status is FixtureStatus.Scheduled or FixtureStatus.Live
               && _relogio.GetUtcNow() < j.Inicio;
    }
}
