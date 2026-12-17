using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Identidade;

/// <summary>
/// E-mail transacional (secao "Email"), enviado pela API do Brevo. Tudo por configuracao/variavel de ambiente;
/// a chave (Email:Brevo:ApiKey) so por secret: nunca em arquivo versionado e nunca em log.
/// </summary>
public sealed class OpcoesEmail
{
    public const string Secao = "Email";

    /// <summary>Remetente (precisa estar validado no Brevo).</summary>
    public string Remetente { get; set; } = "";

    public string NomeRemetente { get; set; } = "Dupla Chance";

    /// <summary>URL publica do front (ex.: https://duplachance.vercel.app): base dos links dos e-mails.</summary>
    public string BaseUrlFront { get; set; } = "";

    public OpcoesBrevo Brevo { get; set; } = new();
}

public sealed class OpcoesBrevo
{
    /// <summary>Chave da API do Brevo. Vazia: nada e enviado e o texto do e-mail (com o link) vai para o log.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// A cada quantos dias o keep-alive consulta a conta no Brevo (GET /v3/account), para a chave nao ficar
    /// inativa. Tambem consulta ao subir. 0 desliga.
    /// </summary>
    public int KeepAliveDias { get; set; } = 30;

    public string BaseUrl { get; set; } = "https://api.brevo.com";

    internal bool Configurado => !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>Um e-mail a enviar. Texto: versao sem HTML (e o que vai para o log quando nao ha chave).</summary>
public sealed record MensagemEmail(string Para, string Assunto, string Html, string Texto);

/// <summary>Envio de e-mail. Devolve false quando nao enviou (sem chave ou falha do provedor); nunca lanca por isso.</summary>
public interface IEnvioEmail
{
    Task<bool> EnviarAsync(MensagemEmail mensagem, CancellationToken ct);
}

/// <summary>
/// Envio pelo Brevo (POST /v3/smtp/email, header api-key). Sem chave: loga o texto do e-mail (que traz o link) em
/// vez de enviar, para dev e para o primeiro deploy. A chave e a senha de ninguem aparecem em log.
/// </summary>
public sealed class BrevoEmail : IEnvioEmail
{
    public const string NomeHttpClient = "brevo";

    private readonly IHttpClientFactory _http;
    private readonly IOptionsMonitor<OpcoesEmail> _opcoes;
    private readonly ILogger<BrevoEmail> _log;

    public BrevoEmail(IHttpClientFactory http, IOptionsMonitor<OpcoesEmail> opcoes, ILogger<BrevoEmail> log)
    {
        _http = http;
        _opcoes = opcoes;
        _log = log;
    }

    public async Task<bool> EnviarAsync(MensagemEmail mensagem, CancellationToken ct)
    {
        var opcoes = _opcoes.CurrentValue;
        if (!opcoes.Brevo.Configurado)
        {
            _log.LogWarning(
                "E-mail NAO enviado (Email:Brevo:ApiKey vazia). Para {Para}, assunto \"{Assunto}\":\n{Texto}",
                MascararEmail(mensagem.Para), mensagem.Assunto, mensagem.Texto);
            return false;
        }

        var corpo = new CorpoBrevo(
            new ContatoBrevo(opcoes.Remetente, opcoes.NomeRemetente),
            [new ContatoBrevo(mensagem.Para, null)],
            mensagem.Assunto,
            mensagem.Html,
            mensagem.Texto);
        try
        {
            using var pedido = new HttpRequestMessage(HttpMethod.Post, Url(opcoes, "/v3/smtp/email"))
            {
                Content = JsonContent.Create(corpo),
            };
            pedido.Headers.Add("api-key", opcoes.Brevo.ApiKey);
            pedido.Headers.Accept.ParseAdd("application/json");
            using var resposta = await _http.CreateClient(NomeHttpClient).SendAsync(pedido, ct);
            if (resposta.IsSuccessStatusCode)
            {
                _log.LogInformation("E-mail \"{Assunto}\" enviado pelo Brevo para {Para}", mensagem.Assunto, MascararEmail(mensagem.Para));
                return true;
            }
            _log.LogError("Brevo recusou o e-mail \"{Assunto}\" para {Para}: HTTP {Status}",
                mensagem.Assunto, MascararEmail(mensagem.Para), (int)resposta.StatusCode);
            return false;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.LogError("Falha ao falar com o Brevo (e-mail \"{Assunto}\"): {Erro}", mensagem.Assunto, e.Message);
            return false;
        }
    }

    internal static Uri Url(OpcoesEmail opcoes, string caminho) => new(new Uri(opcoes.Brevo.BaseUrl.TrimEnd('/') + "/"), caminho.TrimStart('/'));

    /// <summary>"maria.silva@exemplo.com" vira "ma***@exemplo.com": o log identifica o envio sem expor o e-mail inteiro.</summary>
    internal static string MascararEmail(string email)
    {
        var arroba = email.IndexOf('@');
        if (arroba <= 0)
            return "***";
        return $"{email[..Math.Min(2, arroba)]}***{email[arroba..]}";
    }

    private sealed record CorpoBrevo(
        [property: JsonPropertyName("sender")] ContatoBrevo Sender,
        [property: JsonPropertyName("to")] IReadOnlyList<ContatoBrevo> To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("htmlContent")] string HtmlContent,
        [property: JsonPropertyName("textContent")] string TextContent);

    private sealed record ContatoBrevo(
        [property: JsonPropertyName("email")] string Email,
        [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name);
}

/// <summary>
/// Fila de e-mails: quem pede so enfileira e responde na hora. Assim o tempo de resposta do /esqueci-senha e o
/// mesmo com e sem conta (enviar ao Brevo levaria centenas de ms so quando o e-mail existe e denunciaria isso).
/// </summary>
public sealed class FilaEmail
{
    // Limitada: um surto de pedidos nao enche a memoria (descarta os mais antigos; o usuario pode pedir de novo).
    private readonly Channel<MensagemEmail> _canal = Channel.CreateBounded<MensagemEmail>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public void Enfileirar(MensagemEmail mensagem) => _canal.Writer.TryWrite(mensagem);

    internal ChannelReader<MensagemEmail> Leitor => _canal.Reader;
}

/// <summary>Envia, em segundo plano, o que entra na FilaEmail. Falha de um e-mail e logada e nao derruba o servico.</summary>
public sealed class EnvioEmailEmSegundoPlano : BackgroundService
{
    private readonly FilaEmail _fila;
    private readonly IEnvioEmail _envio;
    private readonly ILogger<EnvioEmailEmSegundoPlano> _log;

    public EnvioEmailEmSegundoPlano(FilaEmail fila, IEnvioEmail envio, ILogger<EnvioEmailEmSegundoPlano> log)
    {
        _fila = fila;
        _envio = envio;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var mensagem in _fila.Leitor.ReadAllAsync(ct))
            {
                try
                {
                    await _envio.EnviarAsync(mensagem, ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    _log.LogError("Erro inesperado ao enviar o e-mail \"{Assunto}\": {Erro}", mensagem.Assunto, e.Message);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // desligando
        }
    }
}

/// <summary>
/// Keep-alive da chave do Brevo: ao subir e depois a cada Email:Brevo:KeepAliveDias dias, consulta GET /v3/account
/// (nao envia e-mail). Loga sucesso ou falha, para perceber cedo uma chave revogada. Sem chave ou com 0 dias: nao roda.
/// </summary>
public sealed class BrevoKeepAlive : BackgroundService
{
    private readonly IHttpClientFactory _http;
    private readonly IOptionsMonitor<OpcoesEmail> _opcoes;
    private readonly ILogger<BrevoKeepAlive> _log;

    /// <summary>Espera entre consultas (os testes trocam por uma que nao espera).</summary>
    internal Func<TimeSpan, CancellationToken, Task> Esperar { get; set; } = Task.Delay;

    public BrevoKeepAlive(IHttpClientFactory http, IOptionsMonitor<OpcoesEmail> opcoes, ILogger<BrevoKeepAlive> log)
    {
        _http = http;
        _opcoes = opcoes;
        _log = log;
    }

    internal bool Ativo => _opcoes.CurrentValue.Brevo is { Configurado: true, KeepAliveDias: > 0 };

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!Ativo)
        {
            _log.LogInformation("Keep-alive do Brevo desligado (sem Email:Brevo:ApiKey ou Email:Brevo:KeepAliveDias = 0)");
            return;
        }
        try
        {
            while (!ct.IsCancellationRequested && Ativo)
            {
                await ConsultarContaAsync(ct);
                // Em passos de 1 dia: Task.Delay nao aceita mais de ~49 dias de uma vez.
                for (var dia = 0; dia < _opcoes.CurrentValue.Brevo.KeepAliveDias; dia++)
                    await Esperar(TimeSpan.FromDays(1), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // desligando
        }
    }

    /// <summary>Uma consulta a conta. True quando o Brevo aceitou a chave.</summary>
    internal async Task<bool> ConsultarContaAsync(CancellationToken ct)
    {
        var opcoes = _opcoes.CurrentValue;
        if (!opcoes.Brevo.Configurado)
            return false;
        try
        {
            using var pedido = new HttpRequestMessage(HttpMethod.Get, BrevoEmail.Url(opcoes, "/v3/account"));
            pedido.Headers.Add("api-key", opcoes.Brevo.ApiKey);
            pedido.Headers.Accept.ParseAdd("application/json");
            using var resposta = await _http.CreateClient(BrevoEmail.NomeHttpClient).SendAsync(pedido, ct);
            if (resposta.IsSuccessStatusCode)
            {
                _log.LogInformation("Keep-alive do Brevo: chave ativa (GET /v3/account HTTP {Status})", (int)resposta.StatusCode);
                return true;
            }
            _log.LogError("Keep-alive do Brevo: GET /v3/account respondeu HTTP {Status} (chave invalida ou revogada?)",
                (int)resposta.StatusCode);
            return false;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.LogError("Keep-alive do Brevo: falha ao consultar a conta: {Erro}", e.Message);
            return false;
        }
    }
}
