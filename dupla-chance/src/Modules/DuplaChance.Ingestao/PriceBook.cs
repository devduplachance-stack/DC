using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>Lote vindo de um feed: o catalogo (jogos, mercados, selecoes) e os precos vigentes.</summary>
public sealed record LoteOdds(
    IReadOnlyList<Fixture> Jogos,
    IReadOnlyList<Market> Mercados,
    IReadOnlyList<Selection> Selecoes,
    IReadOnlyList<Price> Precos);

public sealed record SelecaoNoBook(Selection Selecao, Price? Preco);

/// <summary>Preco de uma selecao mudou (odd base do book, estado ou versao). Preco null = saiu do book.</summary>
public sealed record MudancaSelecao(SelectionId Selecao, MarketId Mercado, FixtureId Jogo, Price? Preco);

/// <summary>Mercado abriu ou fechou (estado do feed, jogo encerrado/adiado ou inicio alcancado).</summary>
public sealed record MudancaMercado(MarketId Mercado, FixtureId Jogo, bool Aberto);

/// <summary>
/// Delta de uma operacao no book. CatalogoMudou: entrou ou saiu jogo, mercado ou selecao (quem mostra
/// o book precisa recarregar a lista; o delta so cobre o que ja existia). Reemissao: todos os precos
/// de novo, sem mudanca no book (o fator global de odds mudou e a odd ofertada de todos mudou).
/// </summary>
public sealed record MudancasBook(
    IReadOnlyList<MudancaMercado> Mercados,
    IReadOnlyList<MudancaSelecao> Selecoes,
    bool CatalogoMudou,
    bool Reemissao = false)
{
    public bool Vazia => Mercados.Count == 0 && Selecoes.Count == 0 && !CatalogoMudou;
}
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

    // Estado de aberto/fechado ja publicado de cada mercado: base do delta de mercado (inclusive o
    // fechamento pelo relogio, que nao passa por Atualizar; ver VerificarRelogio).
    private readonly Dictionary<MarketId, bool> _abertosPublicados = new();

    // Jogos encerrados e tirados do book (RemoverJogo): um lote posterior do feed (ex.: a atualizacao
    // periodica do simulado, que manda todos os jogos de novo) nao os traz de volta como agendados. Sem
    // isso, uma aposta nova no mesmo id seria liquidada pelo resultado ja gravado do jogo antigo.
    private readonly HashSet<FixtureId> _encerrados = new();

    // CLV: prob. justa do ULTIMO preco pre-jogo (mercado nao ao vivo, jogo antes do inicio) de cada selecao. Sobrevive
    // a Substituir/RemoverJogo (a liquidacao le depois do fim do jogo); poda as de jogos que comecaram ha mais de 3 dias.
    private readonly Dictionary<SelectionId, (decimal Prob, DateTimeOffset Inicio, MarketId Mercado, FixtureId Jogo)> _fechamento = new();
    public static readonly TimeSpan RetencaoFechamento = TimeSpan.FromDays(3);

    public PriceBook(TimeProvider relogio) => _relogio = relogio;

    /// <summary>Prob. justa de fechamento (ultimo preco pre-jogo antes do inicio) da selecao; null se desconhecida.</summary>
    public decimal? ProbabilidadeJustaDeFechamento(SelectionId selecao)
    {
        lock (_trava)
            return _fechamento.TryGetValue(selecao, out var f) ? f.Prob : null;
    }

    /// <summary>
    /// Linhas de fechamento dos jogos que ja comecaram (inicio &lt;= agora): congeladas, prontas para persistir. Pre-jogo
    /// ainda aberto fica de fora (o fechamento ainda pode mudar).
    /// </summary>
    public IReadOnlyList<FechamentoSelecao> FechamentosDeJogosIniciados(DateTimeOffset agora)
    {
        lock (_trava)
            return _fechamento.Where(kv => kv.Value.Inicio <= agora)
                .Select(kv => new FechamentoSelecao(kv.Key, kv.Value.Mercado, kv.Value.Jogo, kv.Value.Prob, kv.Value.Inicio))
                .ToList();
    }

    /// <summary>
    /// Disparado a cada mudanca (Atualizar, Substituir, VerificarRelogio, ReemitirPrecos) com o delta.
    /// Chamado DENTRO da trava do book, para os deltas sairem na mesma ordem das mudancas: o assinante
    /// tem de ser rapido e nao pode chamar o book de volta (o barramento so enfileira).
    /// </summary>
    public event Action<MudancasBook>? Mudou;

    private long _ciclo;

    /// <summary>
    /// Ciclo do book: sobe a cada mudanca publicada (lote do feed, preco, mercado, relogio, fator global). Quem cacheia
    /// algo derivado do book (ofertas da vitrine, catalogo de busca) recalcula so quando o ciclo muda.
    /// </summary>
    public long Ciclo => Interlocked.Read(ref _ciclo);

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
            var jogo = _jogos.GetValueOrDefault(m.FixtureId);
            // Nomes vao junto: o bilhete congela no aceite o que o cliente viu (nao depende do book depois).
            return new SelectionLink(s.Id, m.Id, m.FixtureId, jogo?.Inicio, AoVivo: EmJogoAoVivo(m, jogo),
                Mandante: jogo?.Mandante, Visitante: jogo?.Visitante, Competicao: jogo?.Liga ?? jogo?.CompetitionId,
                NomeMercado: m.Nome, RotuloSelecao: s.Rotulo);
        }
    }

    /// <summary>
    /// Aberto = o mercado esta no book, esta Open e: pre-jogo, o jogo ainda nao comecou nem foi encerrado;
    /// ao vivo (Market.AoVivo), o jogo esta Live.
    /// </summary>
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
            var antes = FotoSemTrava();
            var aplicados = AplicarSemTrava(lote, agora);
            PublicarSemTrava(antes);
            return aplicados;
        }
    }

    /// <summary>
    /// Pre-jogo com retrato completo por jogo (odds-api.io): para cada jogo PRESENTE no lote, os mercados pre-jogo dele
    /// (e as selecoes de mercados presentes) que nao vieram saem do book; depois aplica o lote como Atualizar. Jogo
    /// ausente do lote (ex.: rodada cortada pelo orcamento) nao e tocado; mercado ao vivo (Market.AoVivo) tambem nao.
    /// O fechamento do CLV ja capturado fica (vive a parte).
    /// </summary>
    public int Reconciliar(LoteOdds lote, DateTimeOffset agora)
    {
        lock (_trava)
        {
            var antes = FotoSemTrava();
            var jogos = lote.Jogos.Select(j => j.Id).ToHashSet();
            var mercadosLote = lote.Mercados.Select(m => m.Id).ToHashSet();
            var selecoesLote = lote.Selecoes.Select(x => x.Id).ToHashSet();
            var mercadosFora = _mercados.Values
                .Where(m => jogos.Contains(m.FixtureId) && !m.AoVivo && !mercadosLote.Contains(m.Id))
                .Select(m => m.Id).ToHashSet();
            var selecoesFora = _selecoes.Values
                .Where(x => mercadosFora.Contains(x.MarketId) || (mercadosLote.Contains(x.MarketId) && !selecoesLote.Contains(x.Id)))
                .Select(x => x.Id).ToList();
            foreach (var id in selecoesFora)
            {
                _selecoes.Remove(id);
                _precos.Remove(id);
                _ordemSelecoes.Remove(id);
            }
            foreach (var id in mercadosFora)
            {
                _mercados.Remove(id);
                _ordemMercados.Remove(id);
            }
            var aplicados = AplicarSemTrava(lote, agora);
            PublicarSemTrava(antes);
            return aplicados;
        }
    }

    private int AplicarSemTrava(LoteOdds lote, DateTimeOffset agora)
    {
        HashSet<MarketId>? mercadosIgnorados = null;
        HashSet<SelectionId>? selecoesIgnoradas = null;
        // Ao vivo manda: um lote pre-jogo (REST, retrato em cache) de jogo que ja comecou nunca troca um mercado AO VIVO
        // por um pre-jogo de mesmo id, nem as selecoes/precos dele. Inicio adiado para o futuro (o pre-jogo voltou a
        // valer) passa. Jogo encerrado: nada entra.
        var inicioLote = lote.Jogos.GroupBy(j => j.Id).ToDictionary(g => g.Key, g => g.Last().Inicio);
        bool JaComecou(FixtureId jogo) =>
            (inicioLote.TryGetValue(jogo, out var i) ? i : _jogos.TryGetValue(jogo, out var j) ? j.Inicio : DateTimeOffset.MinValue) <= agora;
        if (_encerrados.Count > 0 || lote.Mercados.Any(m => !m.AoVivo))
        {
            mercadosIgnorados = lote.Mercados
                .Where(m => _encerrados.Contains(m.FixtureId)
                            || (!m.AoVivo && _mercados.TryGetValue(m.Id, out var atual) && atual.AoVivo && JaComecou(m.FixtureId)))
                .Select(m => m.Id).ToHashSet();
            selecoesIgnoradas = mercadosIgnorados.Count == 0
                ? null
                : lote.Selecoes.Where(x => mercadosIgnorados.Contains(x.MarketId)).Select(x => x.Id).ToHashSet();
            if (mercadosIgnorados.Count == 0) mercadosIgnorados = null;
        }

        foreach (var j in lote.Jogos)
        {
            if (_encerrados.Contains(j.Id)) continue;
            // O pre-jogo (Scheduled, inicio ja passado) nao rebaixa um jogo que o ao vivo ja marcou como Live/Suspended:
            // so o ao vivo (ou o fim) muda esse status. Metadados (nomes, liga, inicio) seguem vindo do lote.
            _jogos[j.Id] = j.Status == FixtureStatus.Scheduled && j.Inicio <= agora && _jogos.TryGetValue(j.Id, out var atual)
                           && atual.Status is FixtureStatus.Live or FixtureStatus.Suspended
                ? j with { Status = atual.Status }
                : j;
        }
        foreach (var m in lote.Mercados)
        {
            if (mercadosIgnorados?.Contains(m.Id) == true) continue;
            _mercados[m.Id] = m;
            _ordemMercados.TryAdd(m.Id, _ordemMercados.Count);
        }
        foreach (var s in lote.Selecoes)
        {
            if (selecoesIgnoradas?.Contains(s.Id) == true) continue;
            _selecoes[s.Id] = s;
            _ordemSelecoes.TryAdd(s.Id, _ordemSelecoes.Count);
        }

        var aplicados = 0;
        foreach (var p in lote.Precos)
        {
            if (selecoesIgnoradas?.Contains(p.SelectionId) == true)
                continue;
            if (_precos.TryGetValue(p.SelectionId, out var atual) && p.Version < atual.Version)
                continue;
            _precos[p.SelectionId] = p;
            aplicados++;
            if (p.ProbabilidadeJusta is { } pj && _selecoes.TryGetValue(p.SelectionId, out var sel)
                && _mercados.TryGetValue(sel.MarketId, out var mk) && !mk.AoVivo
                && _jogos.TryGetValue(mk.FixtureId, out var jogo) && jogo.Inicio > agora)
                _fechamento[p.SelectionId] = (pj, jogo.Inicio, mk.Id, mk.FixtureId);
        }

        if (_fechamento.Count > 50_000)
            foreach (var velho in _fechamento.Where(kv => kv.Value.Inicio < agora - RetencaoFechamento).Select(kv => kv.Key).ToList())
                _fechamento.Remove(velho);

        UltimaAtualizacao = agora;
        return aplicados;
    }

    /// <summary>
    /// Troca o book inteiro pelo lote (troca de fonte: simulado -> real ou vice-versa), para nao
    /// misturar jogos de fontes diferentes. Devolve quantos precos entraram.
    /// </summary>
    public int Substituir(LoteOdds lote, DateTimeOffset agora)
    {
        lock (_trava)
        {
            var antes = FotoSemTrava();
            _jogos.Clear();
            _mercados.Clear();
            _selecoes.Clear();
            _precos.Clear();
            _ordemMercados.Clear();
            _ordemSelecoes.Clear();
            var aplicados = AplicarSemTrava(lote, agora);
            PublicarSemTrava(antes);
            return aplicados;
        }
    }

    /// <summary>
    /// Tira um jogo do book (com mercados, selecoes e precos): jogo encerrado nao fica crescendo a lista
    /// nem o payload do /precos. Publica CatalogoMudou (quem mostra o book recarrega). Devolve se existia.
    /// O jogo fica marcado como encerrado: lotes seguintes do feed com ele sao ignorados.
    /// </summary>
    public bool RemoverJogo(FixtureId jogo)
    {
        lock (_trava)
        {
            _encerrados.Add(jogo);
            if (!_jogos.ContainsKey(jogo))
                return false;
            var antes = FotoSemTrava();
            var mercados = _mercados.Values.Where(m => m.FixtureId == jogo).Select(m => m.Id).ToHashSet();
            var selecoes = _selecoes.Values.Where(x => mercados.Contains(x.MarketId)).Select(x => x.Id).ToList();
            foreach (var id in selecoes)
            {
                _selecoes.Remove(id);
                _precos.Remove(id);
                _ordemSelecoes.Remove(id);
            }
            foreach (var id in mercados)
            {
                _mercados.Remove(id);
                _ordemMercados.Remove(id);
            }
            _jogos.Remove(jogo);
            PublicarSemTrava(antes);
            return true;
        }
    }

    /// <summary>
    /// Publica os mercados que abriram ou fecharam so pelo relogio (inicio do jogo alcancado), sem lote
    /// novo. Chamado periodicamente (VigiaRelogioPrecos); sem mudanca, nao publica nada.
    /// </summary>
    public void VerificarRelogio()
    {
        lock (_trava)
            PublicarSemTrava(FotoSemTrava());
    }

    /// <summary>Publica todos os precos de novo (Reemissao), sem mudar o book: o fator global de odds mudou.</summary>
    public void ReemitirPrecos()
    {
        lock (_trava)
        {
            var selecoes = _precos.Values
                .Select(p => Mudanca(p.SelectionId, p))
                .OfType<MudancaSelecao>()
                .ToList();
            if (selecoes.Count > 0)
            {
                Interlocked.Increment(ref _ciclo);
                Mudou?.Invoke(new MudancasBook([], selecoes, CatalogoMudou: false, Reemissao: true));
            }
        }
    }

    /// <summary>Precos e catalogo antes da operacao (o aberto/fechado anterior e o _abertosPublicados).</summary>
    private sealed record Foto(
        Dictionary<SelectionId, Price> Precos, HashSet<SelectionId> Selecoes, HashSet<MarketId> Mercados,
        Dictionary<FixtureId, (FixtureStatus Status, DateTimeOffset Inicio)> Jogos, HashSet<MarketId> MercadosAoVivo);

    private Foto FotoSemTrava() => new(
        new Dictionary<SelectionId, Price>(_precos), [.. _selecoes.Keys], [.. _mercados.Keys],
        _jogos.ToDictionary(kv => kv.Key, kv => (kv.Value.Status, kv.Value.Inicio)),
        [.. _mercados.Values.Where(m => m.AoVivo).Select(m => m.Id)]);

    private MudancaSelecao? Mudanca(SelectionId id, Price? preco)
        => _selecoes.TryGetValue(id, out var s) && _mercados.TryGetValue(s.MarketId, out var m)
            ? new MudancaSelecao(id, m.Id, m.FixtureId, preco)
            : null;

    /// <summary>Compara com a foto e com o aberto ja publicado; dispara Mudou se algo mudou.</summary>
    private void PublicarSemTrava(Foto antes)
    {
        var mercados = new List<MudancaMercado>();
        foreach (var id in _abertosPublicados.Keys.Union(_mercados.Keys).ToList())
        {
            var agoraAberto = MercadoAbertoSemTrava(id);
            var eraAberto = _abertosPublicados.GetValueOrDefault(id);
            if (agoraAberto != eraAberto && _mercados.TryGetValue(id, out var m))
                mercados.Add(new MudancaMercado(id, m.FixtureId, agoraAberto));
            if (_mercados.ContainsKey(id)) _abertosPublicados[id] = agoraAberto;
            else _abertosPublicados.Remove(id);
        }

        // So selecoes que continuam no catalogo: as que sairam vao pelo CatalogoMudou (recarregar).
        var selecoes = new List<MudancaSelecao>();
        foreach (var (id, preco) in _precos)
        {
            if (antes.Precos.TryGetValue(id, out var anterior)
                && anterior.Odd == preco.Odd && anterior.Estado == preco.Estado && anterior.Version == preco.Version)
                continue;
            if (antes.Selecoes.Contains(id) && Mudanca(id, preco) is { } mudanca)
                selecoes.Add(mudanca);
        }
        foreach (var id in antes.Precos.Keys.Where(id => !_precos.ContainsKey(id) && _selecoes.ContainsKey(id)))
            if (Mudanca(id, null) is { } removido) selecoes.Add(removido);

        // Jogo que mudou de status ou de inicio (ex.: entrou ao vivo) e mercado que virou ao vivo tambem
        // contam: o delta nao carrega esses campos, quem mostra o book recarrega a lista.
        var catalogoMudou = !antes.Selecoes.SetEquals(_selecoes.Keys)
            || !antes.Mercados.SetEquals(_mercados.Keys)
            || antes.Jogos.Count != _jogos.Count
            || _jogos.Any(kv => !antes.Jogos.TryGetValue(kv.Key, out var a) || a.Status != kv.Value.Status || a.Inicio != kv.Value.Inicio)
            || !antes.MercadosAoVivo.SetEquals(_mercados.Values.Where(m => m.AoVivo).Select(m => m.Id));

        var delta = new MudancasBook(mercados, selecoes, catalogoMudou);
        if (!delta.Vazia)
        {
            Interlocked.Increment(ref _ciclo);
            Mudou?.Invoke(delta);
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
                    .OrderBy(m => OrdemMercados.Prioridade(m.Tipo)).ThenBy(m => _ordemMercados[m.Id])
                    .Select(m => new MercadoNoBook(m, MercadoAbertoSemTrava(m.Id), _selecoes.Values
                        .Where(s => s.MarketId == m.Id)
                        .OrderBy(s => _ordemSelecoes[s.Id])
                        .Select(s => new SelecaoNoBook(s, _precos.GetValueOrDefault(s.Id)))
                        .ToList()))
                    .ToList()))
                .ToList();
        }
    }

    /// <summary>Copia de UM jogo (mercados e precos), como em Listar; null se o jogo nao esta no book.</summary>
    public JogoNoBook? ObterJogo(FixtureId jogo)
    {
        lock (_trava)
        {
            if (!_jogos.TryGetValue(jogo, out var j)) return null;
            return new JogoNoBook(j, _mercados.Values
                .Where(m => m.FixtureId == j.Id)
                .OrderBy(m => OrdemMercados.Prioridade(m.Tipo)).ThenBy(m => _ordemMercados[m.Id])
                .Select(m => new MercadoNoBook(m, MercadoAbertoSemTrava(m.Id), _selecoes.Values
                    .Where(s => s.MarketId == m.Id)
                    .OrderBy(s => _ordemSelecoes[s.Id])
                    .Select(s => new SelecaoNoBook(s, _precos.GetValueOrDefault(s.Id)))
                    .ToList()))
                .ToList());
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

        if (!_jogos.TryGetValue(m.FixtureId, out var j))
            return false;

        // Ao vivo: mercado marcado como in-play E jogo Live. So os dois juntos: mercado ao vivo de jogo
        // ainda "agendado" (ou ja encerrado) segue a regra de pre-jogo; mercado pre-jogo de jogo Live
        // fecha no inicio, como sempre.
        if (EmJogoAoVivo(m, j))
            return true;

        // Jogo encerrado, adiado, abandonado ou suspenso fecha os mercados dele. E jogo cujo inicio ja
        // chegou tambem, mesmo "agendado" no feed: sem isso, entre dois ciclos do feed, a odd pre-jogo
        // seguiria aberta com a bola rolando.
        return j.Status is FixtureStatus.Scheduled or FixtureStatus.Live
               && _relogio.GetUtcNow() < j.Inicio;
    }

    private static bool EmJogoAoVivo(Market m, Fixture? j) => m.AoVivo && j?.Status == FixtureStatus.Live;
}
