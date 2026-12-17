using DuplaChance.Shared.Contracts;
using System.Globalization;
using System.Threading.RateLimiting;
using DuplaChance.Seguranca;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DuplaChance.Orquestrador;

/// <summary>Limite de envios de aposta (secao "LimiteApostas"): janela fixa de N requisicoes por usuario.</summary>
public sealed class OpcoesLimiteApostas
{
    public const string Secao = "LimiteApostas";

    /// <summary>Envios de aposta permitidos por usuario (sem usuario: por IP) em cada janela.</summary>
    public int Requisicoes { get; set; } = 20;

    public int JanelaSegundos { get; set; } = 60;
}

/// <summary>
/// Rate limit de POST /api/apostas, no mesmo padrao do LimiteLogin (rate limiter nativo, janela fixa, 429 com
/// Retry-After). Particao: o clientId do token (o usuario); sem ele, o IP (ja o do cliente atras do proxy, pelo
/// ForwardedHeaders). Politica com OnRejected proprio: a mensagem e de aposta, nao a do login.
/// </summary>
public sealed class LimiteApostas : IRateLimiterPolicy<string>
{
    public const string Politica = "apostas-por-usuario";

    public RateLimitPartition<string> GetPartition(HttpContext http)
    {
        var opcoes = http.RequestServices.GetRequiredService<IOptionsMonitor<OpcoesLimiteApostas>>().CurrentValue;
        var chave = http.User.ClientIdDoToken() is { } cliente
            ? $"cliente:{cliente}"
            : $"ip:{http.Connection.RemoteIpAddress?.ToString() ?? "desconhecido"}";
        return RateLimitPartition.GetFixedWindowLimiter(chave, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, opcoes.Requisicoes),
            Window = TimeSpan.FromSeconds(Math.Max(1, opcoes.JanelaSegundos)),
            QueueLimit = 0,
        });
    }

    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => async (contexto, ct) =>
    {
        var resposta = contexto.HttpContext.Response;
        resposta.StatusCode = StatusCodes.Status429TooManyRequests;
        var espera = contexto.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? (int)Math.Ceiling(retry.TotalSeconds) : (int?)null;
        if (espera is { } s)
            resposta.Headers.RetryAfter = s.ToString(CultureInfo.InvariantCulture);
        await resposta.WriteAsJsonAsync(new ErroOrquestrador(espera is { } seg
            ? $"muitas apostas em sequência: tente novamente em {seg} s"
            : "muitas apostas em sequência: tente novamente em instantes", CodigosErro.MuitasTentativas), ct);
    };
}
