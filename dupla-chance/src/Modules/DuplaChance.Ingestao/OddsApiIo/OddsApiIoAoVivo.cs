using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>Como uma conexao terminou: fechamento (codigo/motivo), recusa do handshake ou resync pedido.</summary>
public sealed record FimConexaoWs(
    int? Codigo, string? Motivo, HttpStatusCode? Recusa = null, TimeSpan? RetryAfter = null, bool Resync = false,
    TimeSpan Duracao = default, bool SemEsportes = false);

/// <summary>
/// Ao vivo do odds-api.io pelo WebSocket (Feed:Fonte=oddsapiio + Feed:OddsApiIo:WebSocket=true). IHostedService
/// de instancia unica (a arquitetura ja exige: Render, 1 instancia) com UMA conexao (a chave aceita 2; abrir uma
/// 3a derruba a mais antiga com 1008). O pre-jogo segue pelo REST (OddsApiIoFeedSource).
///
/// URL: channels=odds,scores,status (allowlist: sem "odds" nao vem odds), markets (obrigatorio no canal odds; a
/// uniao dos mercados dos esportes ativos, max 40), sport (os esportes ativos, max 10: TODAS as ligas ao vivo deles,
/// sem o teto de 20 do filtro leagues), status=live, includeOrderBook=true (Betfair), replayComplete=true e lastSeq.
/// Evento de liga que a casa nao oferece (fora do catalogo) e ignorado na ingestao: a varredura /events live ja o
/// marca como ignorado (sem custo extra), e um id novo entre varreduras custa um GET /events/{id}, uma vez.
///
/// Leitura num laco rapido que so enfileira; um worker processa (ProcessadorAoVivo), como a doc pede para nao
/// deixar de responder os pings. Ao conectar (e a cada VarreduraAoVivoSegundos): GET /events live (placar/status
/// nao sao replayados) e settled/cancelled dos jogos acompanhados. resync_required (ou replay_complete
/// resync_required/live depois de lastSeq): snapshot /odds/multi com includeSeq -> lastSeq = X-OddsAPI-Seq ->
/// reconecta com ele.
///
/// Reconexao: no maximo 1 conexao nova por minuto (<see cref="ComIntervaloMinimo"/>), com o backoff de
/// <see cref="AtrasoReconexao"/> por cima: 1000 normal; 1012 restart (1-2 s); 1013 cooldown (alguns segundos);
/// 1008 limite de conexoes (outra conexao da chave nos derrubou: espera mais, nao briga) ou cliente lento
/// (reconecta com lastSeq); 1011/1006 backoff exponencial com jitter; HTTP 429 respeita Retry-After (1 conexao
/// nova/min para quem reconecta sem parar); 426 = sem deflate (erro de configuracao).
/// </summary>
public sealed class OddsApiIoAoVivo : BackgroundService
{
    private readonly OddsApiIoClient _cliente;
    private readonly ProcessadorAoVivo _proc;
    private readonly Func<IConexaoWs> _fabrica;
    private readonly OddsApiIoOpcoes _opcoes;
    private readonly FeedTenisOpcoes _tenis;
    private readonly TimeProvider _relogio;
    private readonly ILogger<OddsApiIoAoVivo> _log;
    private readonly Func<TimeSpan, CancellationToken, Task> _esperar;
    private readonly Random _sorte = new();
    private readonly Dictionary<string, (ResolucaoLigas Ligas, Dictionary<string, int> Eventos, DateTimeOffset Em)> _ligas =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<long> _buscados = new();

    public OddsApiIoAoVivo(
        OddsApiIoClient cliente, ProcessadorAoVivo proc, Func<IConexaoWs> fabrica, IOptions<OddsApiIoOpcoes> opcoes,
        TimeProvider relogio, ILogger<OddsApiIoAoVivo> log, IOptions<FeedTenisOpcoes>? tenis = null,
        Func<TimeSpan, CancellationToken, Task>? esperar = null)
    {
        _cliente = cliente;
        _proc = proc;
        _fabrica = fabrica;
        _opcoes = opcoes.Value;
        _tenis = tenis?.Value ?? new FeedTenisOpcoes();
        _relogio = relogio;
        _log = log;
        _esperar = esperar ?? ((t, ct) => Task.Delay(t, relogio, ct));
    }

    /// <summary>Esportes do ao vivo (as chaves de Mercados; tenis so com Feed:Tenis:Habilitado), max 10.</summary>
    public IReadOnlyList<(string Sport, string Mercados)> Esportes()
        => _opcoes.MercadosAtivos()
            .Where(kv => _tenis.Habilitado || !string.Equals(kv.Key, SportsOddsApiIo.Tenis, StringComparison.OrdinalIgnoreCase))
            .Take(10)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();

    /// <summary>
    /// markets: uniao (sem repetir) dos mercados dos esportes que estao em MercadosAoVivo (os principais do ao vivo;
    /// vazio = todos), max 40.
    /// </summary>
    public string Mercados()
    {
        var aoVivo = (_opcoes.MercadosAoVivo ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var todos = Esportes().SelectMany(e => e.Mercados.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(m => aoVivo.Count == 0 || aoVivo.Contains(m))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (todos.Count > 40)
            _log.LogWarning("odds-api.io WS: {N} mercados configurados; o WebSocket aceita 40, os excedentes ficam de fora", todos.Count);
        return string.Join(',', todos.Take(40));
    }

    /// <summary>Query da conexao (sem a chave, que o client poe). Filtro por sport (slugs, max 10). Null = sem esporte.</summary>
    public string? Query(long? lastSeq)
    {
        var esportes = Esportes().Select(e => e.Sport).ToList();
        if (esportes.Count == 0) return null;
        var q = $"channels=odds,scores,status&markets={Uri.EscapeDataString(Mercados())}&sport={Uri.EscapeDataString(string.Join(',', esportes))}" +
                "&status=live&includeOrderBook=true&replayComplete=true";
        return lastSeq is { } s ? $"{q}&lastSeq={s}" : q;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!_cliente.TemChave)
        {
            _log.LogWarning("odds-api.io WS: Feed:OddsApiIo:WebSocket=true mas sem ApiKey; ao vivo desligado");
            return;
        }
        var falhas = 0;
        DateTimeOffset? ultimaAbertura = null;
        while (!ct.IsCancellationRequested)
        {
            FimConexaoWs fim;
            try
            {
                ultimaAbertura = _relogio.GetUtcNow();
                fim = await ConectarUmaVezAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "odds-api.io WS: falha na conexao; reconectando com backoff");
                fim = new FimConexaoWs(1011, ex.GetType().Name);
            }

            falhas = fim.Duracao >= TimeSpan.FromSeconds(60) || fim.Resync ? 0 : falhas + 1;
            var atraso = ComIntervaloMinimo(AtrasoReconexao(fim, falhas, _opcoes, _sorte.NextDouble()), ultimaAbertura, _relogio.GetUtcNow(), _opcoes);
            _log.Log(fim.Recusa is HttpStatusCode.UpgradeRequired or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? LogLevel.Error : LogLevel.Information,
                "odds-api.io WS: conexao terminou (codigo {Codigo} {Motivo}; recusa {Recusa}; resync {Resync}); reconectando em {Atraso}",
                fim.Codigo, fim.Motivo, fim.Recusa is { } r ? (int)r : null, fim.Resync, atraso);
            try
            {
                await _esperar(atraso, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Quanto esperar antes de reconectar. jitter em [0,1): +-20% no backoff exponencial. Nunca menos de 2 s
    /// (o cooldown de 1013 e de 2 s) nem mais que ReconexaoMaximaSegundos (salvo Retry-After maior).
    /// </summary>
    public static TimeSpan AtrasoReconexao(FimConexaoWs fim, int falhas, OddsApiIoOpcoes o, double jitter = 0.5)
    {
        var inicial = TimeSpan.FromSeconds(Math.Max(2, o.ReconexaoInicialSegundos));
        var maximo = TimeSpan.FromSeconds(Math.Max(o.ReconexaoInicialSegundos, o.ReconexaoMaximaSegundos));
        var exp = TimeSpan.FromSeconds(Math.Min(maximo.TotalSeconds,
            inicial.TotalSeconds * Math.Pow(2, Math.Max(0, falhas - 1)) * (0.8 + 0.4 * Math.Clamp(jitter, 0, 1))));
        if (exp < inicial) exp = inicial;

        if (fim.SemEsportes) return TimeSpan.FromSeconds(Math.Max(60, o.VarreduraAoVivoSegundos));
        if (fim.Resync) return inicial;
        if (fim.Recusa is { } status)
            return status switch
            {
                HttpStatusCode.TooManyRequests => fim.RetryAfter is { } ra && ra > TimeSpan.Zero ? ra : TimeSpan.FromSeconds(60),
                HttpStatusCode.UpgradeRequired => maximo,           // 426: sem permessage-deflate (configuracao)
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => TimeSpan.FromMinutes(10), // chave/plano sem o add-on
                _ => exp,
            };
        return fim.Codigo switch
        {
            1000 => inicial,
            1012 => inicial,                                                   // restart: 1-2 s, com lastSeq
            1013 => TimeSpan.FromSeconds(Math.Max(5, inicial.TotalSeconds)),   // cooldown de 2 s: alguns segundos
            1008 when (fim.Motivo ?? "").Contains("slow", StringComparison.OrdinalIgnoreCase) => inicial,
            1008 => exp < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : exp, // outra conexao da chave: nao brigar
            _ => exp,                                                          // 1006, 1011 e outros
        };
    }

    /// <summary>
    /// No maximo 1 conexao nova por minuto (IntervaloMinimoConexaoSegundos, min 60): o atraso nunca deixa a proxima
    /// abertura cair antes de ultimaAbertura + intervalo. Atraso maior (backoff, Retry-After) fica como esta.
    /// </summary>
    public static TimeSpan ComIntervaloMinimo(TimeSpan atraso, DateTimeOffset? ultimaAbertura, DateTimeOffset agora, OddsApiIoOpcoes o)
    {
        if (ultimaAbertura is not { } ultima) return atraso;
        var falta = ultima.AddSeconds(Math.Max(60, o.IntervaloMinimoConexaoSegundos)) - agora;
        return falta > atraso ? falta : atraso;
    }

    /// <summary>Uma conexao, do handshake ao fechamento. Publico para teste.</summary>
    public async Task<FimConexaoWs> ConectarUmaVezAsync(CancellationToken ct)
    {
        var lastSeq = _proc.LastSeq;
        var query = Query(lastSeq);
        if (query is null)
        {
            _log.LogWarning("odds-api.io WS: nenhum esporte configurado (Feed:OddsApiIo:Mercados); sem conexao");
            return new FimConexaoWs(null, null, SemEsportes: true);
        }

        await using var conexao = _fabrica();
        try
        {
            await conexao.ConectarAsync(_cliente.UriWebSocket(query), ct);
        }
        catch (ConexaoWsRecusadaException ex)
        {
            if (ex.Status == HttpStatusCode.UpgradeRequired)
                _log.LogError("odds-api.io WS: HTTP 426 = conexao sem permessage-deflate (obrigatorio); confira o ClientWebSocket");
            return new FimConexaoWs(null, ex.Message, ex.Status, ex.RetryAfter);
        }

        var inicio = _relogio.GetUtcNow();
        _proc.IniciarConexao(lastSeq is not null);
        await VarrerAsync(ct);

        using var fim = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fila = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        RecebidoWs? fechamento = null;
        var leitor = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var r = await conexao.ReceberAsync(fim.Token);
                    if (r.Fechou) { fechamento = r; break; }
                    await fila.Writer.WriteAsync(r.Texto!, fim.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                fila.Writer.TryComplete();
            }
        }, CancellationToken.None);

        var resync = false;
        var proximaVarredura = inicio.AddSeconds(Math.Max(30, _opcoes.VarreduraAoVivoSegundos));
        try
        {
            await foreach (var texto in fila.Reader.ReadAllAsync(fim.Token))
            {
                var r = _proc.Processar(texto);
                foreach (var id in r.EventosDesconhecidos)
                    await BuscarEventoAsync(id, ct);
                if (r.Acao == AcaoWs.Resync)
                {
                    resync = true;
                    await SnapshotAsync(ct);
                    break;
                }
                if (_relogio.GetUtcNow() >= proximaVarredura)
                {
                    await VarrerAsync(ct);
                    proximaVarredura = _relogio.GetUtcNow().AddSeconds(Math.Max(30, _opcoes.VarreduraAoVivoSegundos));
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }

        if (resync || ct.IsCancellationRequested)
            await conexao.FecharAsync(CancellationToken.None);
        fim.Cancel();
        await leitor;
        return new FimConexaoWs(fechamento?.CodigoFechamento, fechamento?.MotivoFechamento, Resync: resync,
            Duracao: _relogio.GetUtcNow() - inicio);
    }

    /// <summary>
    /// Placar/status nao tem seq nem replay: GET /events live (semeia os jogos do catalogo) e settled/cancelled
    /// das ultimas 24 h para os acompanhados (fim perdido durante a queda). Mais o status das casas.
    /// </summary>
    public async Task VarrerAsync(CancellationToken ct)
    {
        var agora = _relogio.GetUtcNow();
        try
        {
            var invalidas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in await _cliente.CasasAsync(ct))
                if (c.Name is { } n && (c.Active == false || c.Status is "down" || (c.Status is "degraded" && !_opcoes.AceitarCasaDegradada)))
                    invalidas.Add(n);
            _proc.DefinirCasasInvalidas(invalidas);
        }
        catch (OddsApiIoException ex)
        {
            _log.LogWarning("odds-api.io WS: /bookmakers falhou ({Erro})", ex.Message);
        }

        foreach (var (sport, _) in Esportes())
        {
            try
            {
                var ligas = (await LigasAsync(sport, ct))?.Ligas;
                if (ligas is null) continue;
                // Todas as ligas ao vivo do esporte chegam pelo WS: as do catalogo sao semeadas, as outras ficam
                // marcadas como ignoradas (nem odds, nem placar, nem GET /events/{id} para elas).
                foreach (var ev in await _cliente.EventosAsync(sport, agora.AddHours(-6), agora.AddMinutes(5), ct, "live"))
                    _proc.Semear(ev, ev.League?.Slug is { } s && ligas.PorSlug.TryGetValue(s, out var liga) ? liga : null);

                var abertos = _proc.EventosAbertos.ToHashSet();
                if (abertos.Count == 0) continue;
                foreach (var ev in await _cliente.EventosAsync(sport, agora.AddHours(-24), agora, ct, "settled,cancelled"))
                    if (abertos.Contains(ev.Id) && ev.League?.Slug is { } s2 && ligas.PorSlug.TryGetValue(s2, out var liga2))
                        _proc.Semear(ev, liga2);
            }
            catch (OddsApiIoException ex)
            {
                _log.LogWarning("odds-api.io WS: varredura de {Sport} falhou ({Erro})", sport, ex.Message);
            }
        }
    }

    /// <summary>Odds de evento sem metadados: GET /events/{id} uma vez; liga fora do catalogo = ignorado dali em diante.</summary>
    private async Task BuscarEventoAsync(long id, CancellationToken ct)
    {
        if (!_buscados.Add(id)) return;
        try
        {
            var ev = await _cliente.EventoAsync(id, ct);
            if (ev?.Sport?.Slug is not { } sport) return;
            var ligas = (await LigasAsync(sport, ct))?.Ligas;
            _proc.Semear(ev, ev.League?.Slug is { } s && ligas?.PorSlug.TryGetValue(s, out var l) == true ? l : null);
        }
        catch (OddsApiIoException ex)
        {
            _log.LogWarning("odds-api.io WS: /events/{Id} falhou ({Erro})", id, ex.Message);
        }
    }

    /// <summary>resync: snapshot REST dos jogos acompanhados com includeSeq; o seq do snapshot vira o lastSeq.</summary>
    public async Task SnapshotAsync(CancellationToken ct)
    {
        _proc.DefinirLastSeq(null);
        var ids = _proc.EventosAbertos.ToList();
        long? seq = null;
        foreach (var lote in ids.Chunk(OddsApiIoClient.MaxEventosMulti))
        {
            try
            {
                var r = await _cliente.OddsMultiAsync(lote, _opcoes.CasasPedidas(), Mercados(), ct, includeSeq: true);
                _proc.AplicarSnapshot(r.Eventos);
                if (r.Seq is { } s) seq = seq is null ? s : Math.Min(seq.Value, s); // o menor: nada entre os lotes se perde
            }
            catch (OddsApiIoException ex)
            {
                _log.LogWarning("odds-api.io WS: snapshot falhou ({Erro}); reconecta sem lastSeq", ex.Message);
                seq = null;
                break;
            }
        }
        _proc.DefinirLastSeq(seq);
        _log.LogInformation("odds-api.io WS: snapshot REST de {N} jogos; reconectando com lastSeq {Seq}", ids.Count, seq);
    }

    private async Task<(ResolucaoLigas Ligas, Dictionary<string, int> Eventos)?> LigasAsync(string sport, CancellationToken ct)
    {
        var agora = _relogio.GetUtcNow();
        if (_ligas.TryGetValue(sport, out var c) && agora - c.Em < TimeSpan.FromHours(Math.Max(1, _opcoes.CacheLigasHoras)))
            return (c.Ligas, c.Eventos);
        try
        {
            var lista = await _cliente.LigasAsync(sport, ct);
            var r = LigasOddsApiIo.Resolver(sport, lista, _opcoes.Ligas);
            var eventos = lista.Where(l => l.Slug is not null).GroupBy(l => l.Slug!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().EventsCount ?? 0, StringComparer.OrdinalIgnoreCase);
            _ligas[sport] = (r, eventos, agora);
            return (r, eventos);
        }
        catch (OddsApiIoException ex)
        {
            _log.LogWarning("odds-api.io WS: /leagues de {Sport} falhou ({Erro})", sport, ex.Message);
            return c.Ligas is null ? null : (c.Ligas, c.Eventos);
        }
    }
}
