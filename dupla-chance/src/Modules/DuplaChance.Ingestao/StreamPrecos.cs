using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao;

/// <summary>Configuracao "TempoReal:*" do canal SSE de precos.</summary>
public sealed class TempoRealOpcoes
{
    public const string Secao = "TempoReal";

    /// <summary>Comentario ": ping" a cada N segundos sem evento: segura proxies e detecta conexao morta.</summary>
    public int HeartbeatSegundos { get; set; } = 15;

    /// <summary>De quanto em quanto tempo conferir mercados que fecharam pelo relogio (inicio do jogo).</summary>
    public int VerificarRelogioSegundos { get; set; } = 10;

    /// <summary>"retry:" mandado ao navegador: espera antes de o EventSource reconectar sozinho.</summary>
    public int RetryMs { get; set; } = 3000;
}

/// <summary>
/// GET /api/ingestao/precos/stream (text/event-stream). Um evento por mudanca:
/// <code>
/// id: {epoca}-{seq}
/// event: selecao | mercado | catalogo | recarregar
/// data: {json}
/// </code>
/// Last-Event-ID (cabecalho, ou ?ultimoId= para quem reconecta criando outro EventSource): replay do que
/// perdeu, ou "recarregar". Heartbeat ": ping". Ao cair a conexao, o assinante sai do barramento.
/// </summary>
internal static class StreamPrecos
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task Servir(
        HttpContext http, BarramentoPrecos barramento, IOptions<TempoRealOpcoes> opcoes, ILoggerFactory logs)
    {
        var o = opcoes.Value;
        var ct = http.RequestAborted;
        var log = logs.CreateLogger(typeof(StreamPrecos));

        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache, no-store";
        http.Response.Headers["X-Accel-Buffering"] = "no"; // proxies (nginx/Cloud Run) nao seguram o stream
        http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();

        var ultimoId = http.Request.Headers["Last-Event-ID"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(ultimoId))
            ultimoId = http.Request.Query["ultimoId"].FirstOrDefault();

        using var assinatura = barramento.Assinar(ultimoId);
        log.LogDebug("SSE de precos: conectou ({Assinantes} assinantes)", barramento.Assinantes);
        try
        {
            await Escrever(http, $"retry: {Math.Max(500, o.RetryMs)}\n: conectado {barramento.Epoca}\n\n", ct);

            var heartbeat = TimeSpan.FromSeconds(Math.Max(1, o.HeartbeatSegundos));
            Task<bool>? leitura = null;
            while (!ct.IsCancellationRequested)
            {
                leitura ??= assinatura.Leitor.WaitToReadAsync(ct).AsTask();
                var venceu = await Task.WhenAny(leitura, Task.Delay(heartbeat, ct));
                if (venceu != leitura)
                {
                    await Escrever(http, ": ping\n\n", ct);
                    continue;
                }

                var temMais = await leitura;
                leitura = null;
                if (!temMais)
                {
                    // O barramento fechou a fila (cliente lento): pede recarga e encerra; o navegador reconecta.
                    if (assinatura.Estourou is { } motivo)
                        await Escrever(http, Evento(new EventoPreco($"{barramento.Epoca}-0", 0, BarramentoPrecos.TipoRecarregar,
                            new EventoRecarregarResposta(motivo))), ct);
                    break;
                }

                var lote = new StringBuilder();
                while (assinatura.Leitor.TryRead(out var e))
                    lote.Append(Evento(e));
                await Escrever(http, lote.ToString(), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cliente fechou: normal.
        }
        catch (IOException)
        {
            // Conexao caiu no meio da escrita: normal.
        }
        log.LogDebug("SSE de precos: desconectou");
    }

    /// <summary>Formato SSE: id, event, data (JSON numa linha so) e linha em branco.</summary>
    internal static string Evento(EventoPreco e)
        => $"id: {e.Id}\nevent: {e.Tipo}\ndata: {JsonSerializer.Serialize(e.Dados, e.Dados.GetType(), Json)}\n\n";

    private static async Task Escrever(HttpContext http, string texto, CancellationToken ct)
    {
        await http.Response.WriteAsync(texto, ct);
        await http.Response.Body.FlushAsync(ct);
    }
}

/// <summary>
/// Confere periodicamente os mercados que fecharam pelo relogio (inicio do jogo alcancado, sem lote novo)
/// e publica o fechamento no SSE. Tambem cria o barramento no startup (assina o book antes do seed).
/// </summary>
internal sealed class VigiaRelogioPrecos : BackgroundService
{
    private readonly PriceBook _book;
    private readonly TempoRealOpcoes _opcoes;
    private readonly ILogger<VigiaRelogioPrecos> _log;

    public VigiaRelogioPrecos(PriceBook book, BarramentoPrecos barramento, IOptions<TempoRealOpcoes> opcoes, ILogger<VigiaRelogioPrecos> log)
    {
        _ = barramento; // so para existir (e assinar o book) desde o startup
        _book = book;
        _opcoes = opcoes.Value;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, _opcoes.VerificarRelogioSegundos)));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                _book.VerificarRelogio();
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Falha ao conferir mercados fechados pelo relogio");
            }
        }
    }
}
