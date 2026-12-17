using System.Text.Json;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Logging;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>Estado ao vivo de um jogo, para a vitrine (placar e relogio reais).</summary>
public sealed record EstadoJogoAoVivo(int? PlacarCasa, int? PlacarFora, int? Minuto, int? SegundosJogados, bool? RelogioRodando, bool Suspenso);

/// <summary>Leitura do estado ao vivo (placar/relogio) por jogo. Registrado so com o WebSocket do odds-api.io.</summary>
public interface IEstadoAoVivo
{
    EstadoJogoAoVivo? Obter(FixtureId jogo);
}

/// <summary>O que o laco do WebSocket tem de fazer depois de uma mensagem.</summary>
public enum AcaoWs
{
    Nenhuma,
    /// <summary>resync_required, ou replay_complete resync_required/live depois de conectar com lastSeq: snapshot REST + reconectar.</summary>
    Resync,
}

/// <summary>Resultado de uma mensagem: o tipo, a acao e eventos com odds mas sem metadados (buscar em /events/{id}).</summary>
public sealed record ResultadoMensagemWs(string Tipo, AcaoWs Acao, IReadOnlyCollection<long> EventosDesconhecidos);

/// <summary>
/// Processa as mensagens do WebSocket (uma por vez, num worker) e escreve no price book pela MESMA esteira do
/// REST: boards por casa -> OddsApiIoMapeador (ao vivo) -> hierarquia -> Precificacao -> PriceBook.Atualizar
/// (-> barramento -> SSE). Sem I/O: o que precisa de REST (metadados de evento, snapshot) volta para o laco.
///
/// Estado por evento: o Fixture (do book, quando o pre-jogo ja o trouxe, ou de /events), o status, o placar, o
/// relogio e o board de cada casa (created/updated trazem o board inteiro das casas filtradas; deleted e
/// no_markets o limpam).
///
/// SUSPENSAO dirigida por sinal real (substitui o simulador): mudanca de placar (score) suspende todos os
/// mercados do jogo; a proxima mensagem de odds do jogo com timestamp &gt;= o do placar reabre (preco novo
/// depois do gol). Odd velha (MaxIdadeOddAoVivoSegundos) ou que sumiu = mercado suspenso. status settled ->
/// JogoEncerrado (liquidacao existente); cancelled -> Cancelado.
///
/// seq: so as mensagens de odds (created/updated/deleted/no_markets) tem; o maior visto e o lastSeq. Mensagem
/// de odds sem seq e aplicada mas NAO mexe no lastSeq. score/status/clock nao tem seq.
/// </summary>
public sealed class ProcessadorAoVivo : IEstadoAoVivo
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly PriceBook _book;
    private readonly FonteResultados _resultados;
    private readonly IPrecificador _precificador;
    private readonly OddsApiIoOpcoes _opcoes;
    private readonly TimeProvider _relogio;
    private readonly ILogger _log;
    private readonly object _trava = new();
    private readonly Dictionary<long, EstadoEvento> _eventos = new();
    private readonly HashSet<long> _ignorados = new();
    private IReadOnlySet<string> _casasInvalidas = new HashSet<string>();
    private bool _conectouComLastSeq;
    private long? _lastSeq;

    /// <summary>
    /// Placar, relogio ou status de um jogo mudou (para o SSE "aovivo"). Disparado sob a trava do processador; quem
    /// assina so enfileira (BarramentoPrecos.PublicarAoVivo).
    /// </summary>
    public event Action<EventoAoVivoResposta>? EstadoMudou;

    private sealed class EstadoEvento
    {
        public required long Id;
        public Fixture? Jogo;
        public string? Status;
        public OiPlacar? Placar;
        public RelogioPartida? Relogio;
        public readonly Dictionary<string, List<OiMercado>> Boards = new(StringComparer.OrdinalIgnoreCase);
        public long? SuspensoDesde; // timestamp (s) do placar que suspendeu
        public readonly Dictionary<MarketId, Market> Publicados = new();
        public bool Encerrado;
        public EventoAoVivoResposta? Notificado;
    }

    public ProcessadorAoVivo(
        PriceBook book, FonteResultados resultados, IPrecificador precificador, OddsApiIoOpcoes opcoes, TimeProvider relogio, ILogger log)
    {
        _book = book;
        _resultados = resultados;
        _precificador = precificador;
        _opcoes = opcoes;
        _relogio = relogio;
        _log = log;
    }

    /// <summary>Maior seq visto (ponto de retomada). Null = sem seq ainda (ou descartado por resync).</summary>
    public long? LastSeq { get { lock (_trava) return _lastSeq; } }

    /// <summary>Define o lastSeq (snapshot REST: header X-OddsAPI-Seq) ou descarta (null, no resync).</summary>
    public void DefinirLastSeq(long? seq) { lock (_trava) _lastSeq = seq; }

    /// <summary>Nova conexao: com lastSeq, um replay_complete "live" quer dizer que nada perdido foi reenviado (= resync).</summary>
    public void IniciarConexao(bool comLastSeq) { lock (_trava) _conectouComLastSeq = comLastSeq; }

    /// <summary>Casas que nao ancoram preco (down/degraded em /bookmakers).</summary>
    public void DefinirCasasInvalidas(IReadOnlySet<string> casas) { lock (_trava) _casasInvalidas = casas; }

    /// <summary>Eventos acompanhados e ainda nao encerrados (para rebuscar placar/status via /events ao reconectar).</summary>
    public IReadOnlyCollection<long> EventosAbertos { get { lock (_trava) return _eventos.Values.Where(e => !e.Encerrado).Select(e => e.Id).ToList(); } }

    public EstadoJogoAoVivo? Obter(FixtureId jogo)
    {
        if (!long.TryParse(OddsApiIoMapeador.IdEvento(jogo), out var id)) return null;
        lock (_trava)
        {
            if (!_eventos.TryGetValue(id, out var e) || e.Encerrado || e.Status != "live") return null;
            var agora = _relogio.GetUtcNow();
            var placar = PlacarCorrente(e);
            return new EstadoJogoAoVivo(placar?.Casa, placar?.Fora, e.Relogio?.MinutoAgora(agora), e.Relogio?.SegundosAgora(agora),
                e.Relogio?.Rodando, e.SuspensoDesde is not null);
        }
    }

    /// <summary>
    /// Evento conhecido por REST (/events live/settled, ou /events/{id}): metadados, status, placar e relogio.
    /// Settled/cancelled encerra. Liga fora do catalogo: null em liga, e o evento passa a ser ignorado.
    /// </summary>
    public void Semear(OiEvento ev, LigaResolvida? liga)
    {
        lock (_trava)
        {
            if (liga is null)
            {
                _ignorados.Add(ev.Id);
                _eventos.Remove(ev.Id);
                return;
            }
            var e = Estado(ev.Id);
            if (e.Encerrado) return;
            e.Jogo ??= JogoDoBook(ev.Id) ?? OddsApiIoMapeador.MapearJogo(
                new OiEventoOdds(ev.Id, ev.Home, ev.Away, ev.Date, ev.Status, ev.Sport, ev.League, null), liga);
            e.Jogo = e.Jogo with { Inicio = ev.Date };
            if (ev.Scores is not null) e.Placar = ev.Scores;
            if (RelogioPartida.De(ev.Clock, _relogio.GetUtcNow()) is { } r) e.Relogio = r;
            AplicarStatus(e, ev.Status, ev.ReplacedBy);
            Notificar(e);
        }
    }

    /// <summary>Snapshot REST (/odds/multi com includeSeq): boards de cada casa dos eventos acompanhados.</summary>
    public void AplicarSnapshot(IEnumerable<OiEventoOdds> eventos)
    {
        lock (_trava)
        {
            foreach (var ev in eventos)
            {
                if (!_eventos.TryGetValue(ev.Id, out var e) || e.Encerrado) continue;
                e.Boards.Clear();
                foreach (var (casa, mercados) in ev.Bookmakers ?? new())
                    e.Boards[casa] = mercados ?? [];
                Remapear(e);
            }
        }
    }

    public ResultadoMensagemWs Processar(string json)
    {
        OiMensagemWs? m;
        try
        {
            m = JsonSerializer.Deserialize<OiMensagemWs>(json, Json);
        }
        catch (JsonException ex)
        {
            _log.LogWarning("odds-api.io WS: mensagem com JSON invalido ignorada ({Erro})", ex.Message);
            return new ResultadoMensagemWs("invalida", AcaoWs.Nenhuma, []);
        }
        var tipo = m?.Type?.Trim().ToLowerInvariant() ?? "";
        lock (_trava)
        {
            switch (tipo)
            {
                case "welcome":
                    _log.LogInformation("odds-api.io WS: conectado (casas {Casas}; canais {Canais}; mercados {Mercados})",
                        string.Join(",", m!.Bookmakers ?? []), string.Join(",", m.Channels ?? []), string.Join(",", m.MarketFilter ?? []));
                    return Ok(tipo);

                case "created" or "updated" or "deleted" or "no_markets":
                    return Odds(tipo, m!);

                case "score":
                    if (m!.Id is not { } idScore || !_eventos.TryGetValue(idScore, out var es) || es.Encerrado) return Ok(tipo);
                    var antes = PlacarCorrente(es);
                    es.Placar = m.Scores ?? es.Placar;
                    if (RelogioPartida.De(m.Clock, _relogio.GetUtcNow()) is { } rs) es.Relogio = rs;
                    if (PlacarCorrente(es) != antes)
                    {
                        // Gol/ponto: suspende ate chegar preco novo (odds com timestamp >= este).
                        es.SuspensoDesde = m.Timestamp ?? _relogio.GetUtcNow().ToUnixTimeSeconds();
                        _log.LogInformation("odds-api.io WS: placar {Jogo} {Antes} -> {Depois}; mercados suspensos ate o proximo preco",
                            es.Id, Texto(antes), Texto(PlacarCorrente(es)));
                        Remapear(es);
                    }
                    Notificar(es);
                    return Ok(tipo);

                case "status":
                    if (m!.Id is not { } idStatus) return Ok(tipo);
                    if (_ignorados.Contains(idStatus)) return Ok(tipo);
                    if (!_eventos.TryGetValue(idStatus, out var est))
                    {
                        // Encerramento de jogo que so o pre-jogo conhecia (book): vale tambem.
                        if (JogoDoBook(idStatus) is null) return new ResultadoMensagemWs(tipo, AcaoWs.Nenhuma, [idStatus]);
                        est = Estado(idStatus);
                        est.Jogo = JogoDoBook(idStatus);
                    }
                    if (est.Encerrado) return Ok(tipo);
                    if (m.Scores is not null) est.Placar = m.Scores;
                    if (m.Date is { } d && est.Jogo is not null) est.Jogo = est.Jogo with { Inicio = d };
                    if (RelogioPartida.De(m.Clock, _relogio.GetUtcNow()) is { } rst) est.Relogio = rst;
                    AplicarStatus(est, m.Status, m.ReplacedBy);
                    Notificar(est);
                    return Ok(tipo);

                case "clock":
                    if (m!.Id is { } idc && _eventos.TryGetValue(idc, out var ec) && RelogioPartida.De(m.Clock, _relogio.GetUtcNow()) is { } rc)
                    {
                        ec.Relogio = rc;
                        Notificar(ec);
                    }
                    return Ok(tipo);

                case "resync_required":
                    _log.LogWarning("odds-api.io WS: resync_required ({Motivo}); descartando o lastSeq e refazendo pelo REST", m!.Reason);
                    _lastSeq = null;
                    return new ResultadoMensagemWs(tipo, AcaoWs.Resync, []);

                case "replay_complete":
                    var outcome = m!.Outcome?.Trim().ToLowerInvariant();
                    _log.LogInformation("odds-api.io WS: replay_complete ({Outcome}, last_seq {Seq})", outcome, m.LastSeq);
                    if (outcome == "resync_required" || (outcome == "live" && _conectouComLastSeq))
                    {
                        _lastSeq = null;
                        return new ResultadoMensagemWs(tipo, AcaoWs.Resync, []);
                    }
                    return Ok(tipo);

                default:
                    return Ok(tipo); // tipo desconhecido: ignora (a doc pede tolerancia)
            }
        }
    }

    private ResultadoMensagemWs Odds(string tipo, OiMensagemWs m)
    {
        // seq: so cresce; replay depois de restart pode trazer seq <= lastSeq (aplica, mantem o maior). Sem seq: nao mexe.
        if (m.Seq is { } seq && (_lastSeq is null || seq > _lastSeq))
            _lastSeq = seq;
        if (m.Id is not { } id || string.IsNullOrWhiteSpace(m.Bookie) || _ignorados.Contains(id))
            return Ok(tipo);

        var e = Estado(id);
        if (e.Encerrado) return Ok(tipo);
        if (tipo is "created" or "updated")
        {
            e.Boards[m.Bookie] = m.Markets ?? [];
            if (e.SuspensoDesde is { } desde && (m.Timestamp ?? long.MaxValue) >= desde)
                e.SuspensoDesde = null; // preco novo depois do placar: reabre
        }
        else
            e.Boards.Remove(m.Bookie);

        e.Jogo ??= JogoDoBook(id);
        if (e.Jogo is null)
            return new ResultadoMensagemWs(tipo, AcaoWs.Nenhuma, [id]);
        // Odds na conexao status=live = o servidor ja o considera ao vivo.
        e.Status ??= "live";
        Remapear(e);
        return Ok(tipo);
    }

    private void AplicarStatus(EstadoEvento e, string? status, long? replacedBy)
    {
        var st = status?.Trim().ToLowerInvariant();
        if (st is null) return;
        e.Status = st;
        if (st is "settled" or "cancelled")
        {
            Encerrar(e, st, replacedBy);
            return;
        }
        if (st == "live") Remapear(e);
    }

    /// <summary>
    /// Fim real: monta o JogoEncerrado pelo placar (ResultadoOddsApiIo). Placar incompleto: loga e NAO encerra
    /// (status volta para "live" ate um placar completo chegar pela varredura). Encerrado: fecha no book,
    /// tira do book e publica na fonte de resultados (o Orquestrador grava resultado_jogo e liquida).
    /// </summary>
    private void Encerrar(EstadoEvento e, string status, long? replacedBy)
    {
        if (e.Jogo is null) return;
        var agora = _relogio.GetUtcNow();
        var fim = ResultadoOddsApiIo.Encerramento(e.Jogo.Id, Esportes.DoJogo(e.Jogo), status, e.Placar, agora,
            ResultadoOddsApiIo.MelhorDe(e.Jogo.CompetitionId));
        if (fim is null)
        {
            _log.LogWarning("odds-api.io: {Jogo} {Status} sem placar completo ({Placar}); nao liquidado automaticamente ainda",
                e.Jogo.Id.Value, status, Texto(PlacarCorrente(e)));
            // Na duvida, indisponivel: o jogo acabou para o provedor, nada fica aberto ate o placar completo.
            var suspensos = e.Publicados.Values.Select(mk => mk with { Estado = PriceState.Suspended }).ToList();
            foreach (var mk in suspensos) e.Publicados[mk.Id] = mk;
            if (suspensos.Count > 0) _book.Atualizar(new LoteOdds([], suspensos, [], []), agora);
            return;
        }
        e.Encerrado = true;
        if (replacedBy is { } novo)
            _log.LogWarning("odds-api.io: {Jogo} re-emitido como {Novo}; o antigo e cancelado (apostas devolvidas)", e.Jogo.Id.Value, novo);
        _book.Atualizar(new LoteOdds([e.Jogo with { Status = fim.Status is StatusEncerramento.Encerrado or StatusEncerramento.Desistencia ? FixtureStatus.Finished : FixtureStatus.Abandoned }],
            [], [], []), agora);
        _book.RemoverJogo(e.Jogo.Id);
        _log.LogInformation("odds-api.io: fim de jogo real {Jogo} {Placar} ({Status})", e.Jogo.Id.Value,
            fim.SetsCasa is { } sc ? $"{fim.PlacarCasa}-{fim.PlacarFora} games, sets {sc}-{fim.SetsFora}" : $"{fim.PlacarCasa}-{fim.PlacarFora}", fim.Status);
        _resultados.Publicar(fim);
    }

    /// <summary>
    /// Boards -> mercados ao vivo (mesma esteira do REST) -> book. Mercado que sumiu (odd velha, casa sem o
    /// mercado) ou jogo suspenso pelo placar: o mercado vai SUSPENSO. Preco so ganha versao nova se a odd mudou.
    /// </summary>
    private void Remapear(EstadoEvento e)
    {
        if (e.Jogo is null || e.Encerrado || e.Status != "live") return;
        var agora = _relogio.GetUtcNow();
        var jogo = e.Jogo = e.Jogo with { Status = FixtureStatus.Live };
        var ctx = new ContextoMapeamento(agora, _opcoes, _opcoes.Referencia.Niveis(), _casasInvalidas, _precificador);
        var evento = new OiEventoOdds(e.Id, jogo.Mandante, jogo.Visitante, jogo.Inicio, "live", null, null,
            e.Boards.ToDictionary(kv => kv.Key, kv => kv.Value));
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        var ancoras = new List<AncoraMercado>();
        OddsApiIoMapeador.MapearMercados(jogo, evento, ctx, mercados, selecoes, precos, ancoras, aoVivo: true, placar: PlacarCorrente(e));

        var suspenso = e.SuspensoDesde is not null;
        if (suspenso)
            mercados = mercados.Select(mk => mk with { Estado = PriceState.Suspended }).ToList();
        var ids = mercados.Select(mk => mk.Id).ToHashSet();
        var sumidos = e.Publicados.Values.Where(mk => !ids.Contains(mk.Id)).Select(mk => mk with { Estado = PriceState.Suspended }).ToList();

        // Versao: so muda com a odd (aceite compara versao); sempre maior que a do book.
        var precosNovos = new List<Price>();
        foreach (var p in precos)
        {
            var atual = _book.ObterPreco(p.SelectionId);
            if (atual is not null && atual.Odd == p.Odd) continue;
            precosNovos.Add(p with { Version = Math.Max(p.Version, (atual?.Version ?? 0) + 1) });
        }

        foreach (var mk in mercados) e.Publicados[mk.Id] = mk;
        foreach (var mk in sumidos) e.Publicados[mk.Id] = mk;
        _book.Atualizar(new LoteOdds([jogo], mercados.Concat(sumidos).ToList(), selecoes, precosNovos), agora);
        Notificar(e);
        foreach (var a in ancoras)
            _log.LogDebug("odds-api.io WS: {Mercado} ancorado por {Fonte} (tier {Tier})", a.Mercado.Value, a.Fonte, a.Tier);
    }

    /// <summary>Placar corrente: futebol, ft depois do fim do 2o tempo; durante o jogo, o de cabeca.</summary>
    private static (int Casa, int Fora)? PlacarCorrente(EstadoEvento e)
        => e.Placar is { Home: { } h, Away: { } a } ? (h, a) : e.Placar?.Periodo("ft");

    private static string Texto((int Casa, int Fora)? p) => p is { } x ? $"{x.Casa}-{x.Fora}" : "?";

    private EstadoEvento Estado(long id)
    {
        if (!_eventos.TryGetValue(id, out var e))
            _eventos[id] = e = new EstadoEvento { Id = id };
        return e;
    }

    private Fixture? JogoDoBook(long id)
    {
        var fid = OddsApiIoMapeador.IdJogo(id);
        return _book.Listar().FirstOrDefault(j => j.Jogo.Id == fid)?.Jogo;
    }

    private static ResultadoMensagemWs Ok(string tipo) => new(tipo, AcaoWs.Nenhuma, []);

    /// <summary>Avisa o SSE se o retrato visivel (placar, minuto, relogio, suspensao, status) mudou.</summary>
    private void Notificar(EstadoEvento e)
    {
        if (e.Jogo is null || e.Status is null) return;
        var agora = _relogio.GetUtcNow();
        var placar = PlacarCorrente(e);
        var ev = new EventoAoVivoResposta(e.Jogo.Id.Value, e.Status, placar?.Casa, placar?.Fora, e.Relogio?.MinutoAgora(agora),
            e.Relogio?.SegundosAgora(agora), e.Relogio?.Rodando, e.SuspensoDesde is not null);
        if (ev == e.Notificado) return;
        e.Notificado = ev;
        try
        {
            EstadoMudou?.Invoke(ev);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "odds-api.io WS: falha ao publicar o estado ao vivo de {Jogo}", e.Id);
        }
    }
}
