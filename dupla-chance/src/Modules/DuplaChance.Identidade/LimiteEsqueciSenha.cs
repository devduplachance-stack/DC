using System.Globalization;
using System.Threading.RateLimiting;
using DuplaChance.Shared.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DuplaChance.Identidade;

/// <summary>Limite do POST /api/identidade/esqueci-senha por IP (secao "LimiteEsqueciSenha"): janela fixa de N pedidos.</summary>
public sealed class OpcoesLimiteEsqueciSenha
{
    public const string Secao = "LimiteEsqueciSenha";

    /// <summary>Pedidos de redefinicao permitidos por IP em cada janela.</summary>
    public int Requisicoes { get; set; } = 5;

    public int JanelaSegundos { get; set; } = 900;
}

/// <summary>
/// Rate limit do "esqueci minha senha", no mesmo padrao do LimiteLogin (rate limiter nativo, janela fixa por IP,
/// 429 com Retry-After e corpo ErroIdentidade). Segura quem usa o endpoint para disparar e-mails em massa ou para
/// sondar a base. Politica com OnRejected proprio: a mensagem nao e a do login.
/// </summary>
public sealed class LimiteEsqueciSenha : IRateLimiterPolicy<string>
{
    public const string Politica = "esqueci-senha-por-ip";

    public RateLimitPartition<string> GetPartition(HttpContext http)
    {
        var opcoes = http.RequestServices.GetRequiredService<IOptionsMonitor<OpcoesLimiteEsqueciSenha>>().CurrentValue;
        var ip = http.Connection.RemoteIpAddress?.ToString() ?? "desconhecido";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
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
        await resposta.WriteAsJsonAsync(new ErroIdentidade(CodigosErro.MuitasTentativas,
            espera is { } seg
                ? $"Muitos pedidos de redefinição deste endereço. Tente novamente em {Math.Max(1, (seg + 59) / 60)} min."
                : "Muitos pedidos de redefinição deste endereço. Tente novamente mais tarde."), ct);
    };
}
