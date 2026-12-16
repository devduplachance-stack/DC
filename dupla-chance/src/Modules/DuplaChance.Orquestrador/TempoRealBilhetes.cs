using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using DuplaChance.Shared.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Orquestrador;

/// <summary>
/// Bilhete liquidado, para o navegador do dono: status, retorno creditado e o saldo disponivel logo
/// depois do credito. ClienteId nao vai no JSON do SSE (o stream ja e do proprio cliente).
/// </summary>
public sealed record BilheteLiquidadoEvento(Guid ClienteId, Guid BilheteId, string Status, decimal ValorPago, decimal Saldo);

/// <summary>Dados do evento "bilhete" no SSE.</summary>
public sealed record EventoBilheteResposta(Guid BilheteId, string Status, decimal ValorPago, decimal Saldo);

/// <summary>
/// Barramento em memoria das liquidacoes, por cliente (singleton, thread-safe). Mesmo desenho do
/// BarramentoPrecos, mais simples: sem replay (quem reconecta recarrega bilhetes e saldo pela API) e
/// fila limitada por assinante (cliente lento perde evento, nao trava a liquidacao).
/// </summary>
public sealed class BarramentoBilhetes
{
    public const int CapacidadePorAssinante = 256;

    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Assinatura, byte>> _assinantes = new();

    public int Assinantes => _assinantes.Values.Sum(a => a.Count);

    public Assinatura Assinar(Guid clienteId)
    {
        var a = new Assinatura(this, clienteId);
        _assinantes.GetOrAdd(clienteId, _ => new()).TryAdd(a, 0);
        return a;
    }

    public void Publicar(BilheteLiquidadoEvento evento)
    {
        if (!_assinantes.TryGetValue(evento.ClienteId, out var doCliente))
            return;
        foreach (var a in doCliente.Keys)
            a.Fila.Writer.TryWrite(evento); // cheia: descarta o mais antigo (DropOldest)
    }

    private void Sair(Assinatura a)
    {
        if (_assinantes.TryGetValue(a.ClienteId, out var doCliente))
            doCliente.TryRemove(a, out _);
    }

    public sealed class Assinatura : IDisposable
    {
        private readonly BarramentoBilhetes _dono;

        internal Assinatura(BarramentoBilhetes dono, Guid clienteId)
        {
            _dono = dono;
            ClienteId = clienteId;
        }

        public Guid ClienteId { get; }

        internal Channel<BilheteLiquidadoEvento> Fila { get; } = Channel.CreateBounded<BilheteLiquidadoEvento>(
            new BoundedChannelOptions(CapacidadePorAssinante) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

        public ChannelReader<BilheteLiquidadoEvento> Leitor => Fila.Reader;

        public void Dispose()
        {
            _dono.Sair(this);
            Fila.Writer.TryComplete();
        }
    }
}

/// <summary>
/// GET /api/bilhetes/stream (text/event-stream, so Cliente, com o Bearer no cabecalho: o front le com
/// fetch, nao com EventSource). Um evento por bilhete liquidado do proprio cliente:
/// <code>
/// event: bilhete
/// data: {"bilheteId":"...","status":"Ganho","valorPago":185.00,"saldo":585.00}
/// </code>
/// Heartbeat ": ping". Sem replay: ao (re)conectar, o front recarrega bilhetes e saldo.
/// </summary>
internal static class StreamBilhetes
{
    public const string TipoBilhete = "bilhete";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(15);

    public static async Task Servir(HttpContext http, Guid clienteId, BarramentoBilhetes barramento)
    {
        var ct = http.RequestAborted;
        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache, no-store";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();

        using var assinatura = barramento.Assinar(clienteId);
        try
        {
            await Escrever(http, ": conectado\n\n", ct);
            Task<bool>? leitura = null;
            while (!ct.IsCancellationRequested)
            {
                leitura ??= assinatura.Leitor.WaitToReadAsync(ct).AsTask();
                if (await Task.WhenAny(leitura, Task.Delay(Heartbeat, ct)) != leitura)
                {
                    await Escrever(http, ": ping\n\n", ct);
                    continue;
                }
                if (!await leitura)
                    break;
                leitura = null;
                while (assinatura.Leitor.TryRead(out var e))
                    await Escrever(http, Evento(e), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
    }

    internal static string Evento(BilheteLiquidadoEvento e)
        => $"event: {TipoBilhete}\ndata: {JsonSerializer.Serialize(new EventoBilheteResposta(e.BilheteId, e.Status, e.ValorPago, e.Saldo), Json)}\n\n";

    private static async Task Escrever(HttpContext http, string texto, CancellationToken ct)
    {
        await http.Response.WriteAsync(texto, ct);
        await http.Response.Body.FlushAsync(ct);
    }
}

/// <summary>Configuracao "Liquidacao:*" da liquidacao automatica.</summary>
public sealed class LiquidacaoOpcoes
{
    public const string Secao = "Liquidacao";

    /// <summary>Varredura periodica (reconciliacao): liquida jogo com resultado gravado e selecao pendente.</summary>
    public bool ReconciliacaoHabilitada { get; set; } = true;

    public int ReconciliacaoIntervaloSegundos { get; set; } = 60;

    /// <summary>
    /// Liquidacao externa (cauda longa via ILiquidacaoExternaPort): intervalo do job. Minimo 60 s (o provedor
    /// pede reenvio no maximo 1x por minuto por selecao). So roda com a porta registrada.
    /// </summary>
    public int ExternaIntervaloSegundos { get; set; } = 60;

    /// <summary>
    /// CLV duravel: intervalo da captura do fechamento (jogos que comecaram -> tabela fechamento_clv). Minimo 5 s.
    /// </summary>
    public int CapturaFechamentoIntervaloSegundos { get; set; } = 30;
}

/// <summary>
/// Liquidacao automatica, por dois caminhos que convergem no LiquidacaoService (idempotente):
/// 1) evento: assina a fonte de resultados (IFonteResultado); ao receber o fim de jogo, GRAVA o resultado
///    na hora (resultado_jogo) e enfileira; a fila e consumida um de cada vez, num escopo proprio.
/// 2) reconciliacao: a cada Liquidacao:ReconciliacaoIntervaloSegundos, liquida todo jogo com resultado
///    gravado e selecao ainda pendente (evento perdido, API reiniciada no meio). Tambem preenche os nomes
///    das selecoes de bilhetes antigos (sem a descricao do aceite) enquanto o book ainda tiver o jogo.
/// Rodar os dois nao paga em dobro: selecao apurada e bilhete liquidado sao pulados, e o retorno usa a
/// chave premio:{bilhete}. Sem fonte registrada, o caminho 1 fica parado.
/// </summary>
public sealed class LiquidacaoAutomatica : BackgroundService
{
    private readonly IServiceScopeFactory _escopos;
    private readonly IFonteResultado? _fonte;
    private readonly TimeProvider _relogio;
    private readonly ILogger<LiquidacaoAutomatica> _log;
    private readonly LiquidacaoOpcoes _opcoes;
    private readonly HashSet<long> _semDescricao = new(); // selecoes que o book ja nao tinha: nao tenta de novo
    private readonly Channel<JogoEncerrado> _fila = Channel.CreateUnbounded<JogoEncerrado>(new UnboundedChannelOptions { SingleReader = true });

    public LiquidacaoAutomatica(
        IServiceScopeFactory escopos, TimeProvider relogio, ILogger<LiquidacaoAutomatica> log,
        IFonteResultado? fonte = null, IOptions<LiquidacaoOpcoes>? opcoes = null)
    {
        _escopos = escopos;
        _fonte = fonte;
        _relogio = relogio;
        _log = log;
        _opcoes = opcoes?.Value ?? new LiquidacaoOpcoes();
        // Assina ja no construtor (startup): nenhum fim de jogo publicado antes do ExecuteAsync se perde.
        if (_fonte is not null)
            _fonte.JogoEncerrado += AoEncerrar;
    }

    /// <summary>
    /// Grava o resultado antes de enfileirar: se o processo cair com o evento na fila, a reconciliacao
    /// liquida a partir do gravado. Rapido (uma linha); falhou a gravacao, enfileira mesmo assim.
    /// </summary>
    private void AoEncerrar(JogoEncerrado fim)
    {
        try
        {
            using var escopo = _escopos.CreateScope();
            escopo.ServiceProvider.GetRequiredService<LiquidacaoService>().RegistrarResultado(fim, _relogio.GetUtcNow());
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Falha ao gravar o resultado do jogo {Jogo}; segue pela fila", fim.JogoId.Value);
        }
        _fila.Writer.TryWrite(fim);
    }

    protected override Task ExecuteAsync(CancellationToken ct)
        => Task.WhenAll(ConsumirEventos(ct), Reconciliar(ct));

    private async Task ConsumirEventos(CancellationToken ct)
    {
        try
        {
            await foreach (var fim in _fila.Reader.ReadAllAsync(ct))
            {
                try
                {
                    using var escopo = _escopos.CreateScope();
                    escopo.ServiceProvider.GetRequiredService<LiquidacaoService>()
                        .LiquidarJogo(fim, fim.EncerradoEm ?? _relogio.GetUtcNow());
                }
                catch (Exception ex)
                {
                    // Nada creditado em dobro se repetir (chaves idempotentes); a reconciliacao tenta de novo.
                    _log.LogError(ex, "Falha ao liquidar o fim de jogo {Jogo}", fim.JogoId.Value);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task Reconciliar(CancellationToken ct)
    {
        if (!_opcoes.ReconciliacaoHabilitada)
            return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, _opcoes.ReconciliacaoIntervaloSegundos)), _relogio);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                PassoReconciliacao();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>Um passo da varredura (publico para teste): reconcilia e preenche descricoes faltando.</summary>
    public void PassoReconciliacao()
    {
        try
        {
            using var escopo = _escopos.CreateScope();
            var sp = escopo.ServiceProvider;
            sp.GetRequiredService<LiquidacaoService>().Reconciliar(_relogio.GetUtcNow());
            if (sp.GetService<IOddsIngestionPort>() is { } odds)
                DescricoesBilhetes.Preencher(sp.GetRequiredService<OrquestradorDbContext>(), odds, _semDescricao);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Falha na reconciliacao da liquidacao");
        }
    }

    public override void Dispose()
    {
        if (_fonte is not null)
            _fonte.JogoEncerrado -= AoEncerrar;
        base.Dispose();
    }
}

/// <summary>
/// Preenchimento (backfill) da descricao das selecoes de bilhetes aceitos antes de o aceite gravar nomes:
/// pega do book enquanto o jogo ainda estiver la; se o book nao tem mais a selecao, fica null (e nao tenta
/// de novo neste processo). Em lotes pequenos.
/// </summary>
public static class DescricoesBilhetes
{
    public const int Lote = 200;

    public static int Preencher(OrquestradorDbContext db, IOddsIngestionPort odds, ISet<long> semDescricao)
    {
        var faltando = db.Set<BilheteSelecao>()
            .Where(s => s.Mandante == null && s.NomeMercado == null)
            .OrderBy(s => s.Id)
            .AsEnumerable()
            .Where(s => !semDescricao.Contains(s.Id))
            .Take(Lote)
            .ToList();
        var preenchidas = 0;
        foreach (var s in faltando)
        {
            // A linha sai do proprio id (total_gols_2.5, handicap_-0.75): vale mesmo sem o book.
            var linha = AvaliadorMercado.LinhaDoTipo(AvaliadorMercado.TipoEOpcao(s.FixtureId, s.MarketId, s.SelectionId).Tipo);
            var v = odds.ObterVinculo(new SelectionId(s.SelectionId));
            if (v?.NomeMercado is null)
                semDescricao.Add(s.Id);
            if (s.Descrever(v?.Mandante, v?.Visitante, v?.Competicao, v?.NomeMercado, v?.RotuloSelecao, linha))
                preenchidas++;
        }
        if (preenchidas > 0)
            db.SaveChanges();
        return preenchidas;
    }
}
