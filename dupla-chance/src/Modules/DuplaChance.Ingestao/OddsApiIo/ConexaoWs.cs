using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>Uma mensagem recebida: texto, ou o fechamento (codigo e motivo; 1006 = caiu sem frame de close).</summary>
public sealed record RecebidoWs(string? Texto, int? CodigoFechamento = null, string? MotivoFechamento = null)
{
    public bool Fechou => Texto is null;
}

/// <summary>
/// O servidor recusou o handshake: 429 (reconexao demais: Retry-After), 426 (sem permessage-deflate), 401/403
/// (chave/plano sem o add-on de WebSocket), 400 (filtro invalido).
/// </summary>
public sealed class ConexaoWsRecusadaException : Exception
{
    public ConexaoWsRecusadaException(HttpStatusCode? status, TimeSpan? retryAfter, string mensagem, Exception? interna = null)
        : base(mensagem, interna)
    {
        Status = status;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode? Status { get; }
    public TimeSpan? RetryAfter { get; }
}

/// <summary>Conexao WebSocket (abstraida para teste). Uma por vez.</summary>
public interface IConexaoWs : IAsyncDisposable
{
    Task ConectarAsync(Uri uri, CancellationToken ct);
    Task<RecebidoWs> ReceberAsync(CancellationToken ct);
    Task FecharAsync(CancellationToken ct);
}

/// <summary>
/// ClientWebSocket com permessage-deflate (OBRIGATORIO no odds-api.io: sem ele, HTTP 426), keepalive de 30 s
/// (o servidor pinga a cada 30 s e derruba quem nao responde por 180 s; o .NET responde os pings sozinho) e
/// os detalhes HTTP do handshake (status/Retry-After de uma recusa). A URI leva a chave: nenhuma mensagem
/// daqui a inclui.
/// </summary>
public sealed class ConexaoWsCliente : IConexaoWs
{
    private readonly ClientWebSocket _ws = Criar();

    /// <summary>ClientWebSocket configurado (publico para o teste conferir o deflate).</summary>
    public static ClientWebSocket Criar()
    {
        var ws = new ClientWebSocket();
        ws.Options.DangerousDeflateOptions = new WebSocketDeflateOptions
        {
            ClientMaxWindowBits = 15,
            ServerMaxWindowBits = 15,
            ClientContextTakeover = true,
            ServerContextTakeover = true,
        };
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        ws.Options.CollectHttpResponseDetails = true;
        return ws;
    }

    public async Task ConectarAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            await _ws.ConnectAsync(uri, ct);
        }
        catch (WebSocketException ex)
        {
            var status = _ws.HttpStatusCode == 0 ? (HttpStatusCode?)null : _ws.HttpStatusCode;
            TimeSpan? retry = null;
            if (_ws.HttpResponseHeaders?.TryGetValue("Retry-After", out var v) == true
                && int.TryParse(v.FirstOrDefault(), out var segundos))
                retry = TimeSpan.FromSeconds(segundos);
            throw new ConexaoWsRecusadaException(status, retry,
                $"odds-api.io WS: handshake recusado ({(status is { } s ? $"HTTP {(int)s}" : ex.WebSocketErrorCode.ToString())}).", ex);
        }
    }

    public async Task<RecebidoWs> ReceberAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var corpo = new MemoryStream();
        try
        {
            while (true)
            {
                var r = await _ws.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close)
                    return new RecebidoWs(null, (int?)_ws.CloseStatus ?? 1005, _ws.CloseStatusDescription);
                corpo.Write(buffer, 0, r.Count);
                if (r.EndOfMessage)
                    return new RecebidoWs(Encoding.UTF8.GetString(corpo.GetBuffer(), 0, (int)corpo.Length));
            }
        }
        catch (WebSocketException)
        {
            // Sem frame de close (rede caiu / pings sem resposta): 1006, como nos outros clientes.
            return new RecebidoWs(null, 1006, "sem frame de close");
        }
    }

    public async Task FecharAsync(CancellationToken ct)
    {
        if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "reconectando", ct);
            }
            catch (WebSocketException)
            {
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _ws.Dispose();
        return ValueTask.CompletedTask;
    }
}
