using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DuplaChance.Identidade;

/// <summary>
/// Limite de tentativas de login por IP (secao "LimiteLogin"): janela fixa de N requisicoes. Complementa
/// o bloqueio por usuario do 2FA, que nao segura quem tenta varios usuarios do mesmo endereco.
/// </summary>
public sealed class OpcoesLimiteLogin
{
    public const string Secao = "LimiteLogin";

    /// <summary>Requisicoes de login permitidas por IP em cada janela.</summary>
    public int Requisicoes { get; set; } = 10;

    public int JanelaSegundos { get; set; } = 60;
}

public static class LimiteLogin
{
    public const string Politica = "login-por-ip";
    public const string CodigoErro = "MuitasTentativasLogin";

    /// <summary>
    /// Registra a politica (rate limiter nativo do ASP.NET Core). Os limites sao lidos da configuracao
    /// na primeira requisicao de cada IP, entao os testes podem afrouxar ou apertar via config.
    ///
    /// Atras de proxy/balanceador, RemoteIpAddress so e o IP do cliente porque a API aplica o
    /// ForwardedHeaders (X-Forwarded-For) antes do rate limiter (Program.cs, ProxyReverso:Habilitado);
    /// sem ele, todos os clientes cairiam na mesma particao.
    /// </summary>
    public static IServiceCollection AddLimiteLogin(this IServiceCollection services)
    {
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(Politica, http =>
            {
                var opcoes = http.RequestServices.GetRequiredService<IOptionsMonitor<OpcoesLimiteLogin>>().CurrentValue;
                var ip = http.Connection.RemoteIpAddress?.ToString() ?? "desconhecido";
                return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, opcoes.Requisicoes),
                    Window = TimeSpan.FromSeconds(Math.Max(1, opcoes.JanelaSegundos)),
                    QueueLimit = 0,
                });
            });
            o.OnRejected = async (contexto, ct) =>
            {
                var resposta = contexto.HttpContext.Response;
                var espera = contexto.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry)
                    ? (int)Math.Ceiling(retry.TotalSeconds)
                    : (int?)null;
                if (espera is { } s)
                    resposta.Headers.RetryAfter = s.ToString(CultureInfo.InvariantCulture);
                await resposta.WriteAsJsonAsync(new ErroIdentidade(CodigoErro,
                    espera is { } seg
                        ? $"muitas tentativas de login deste endereço: tente novamente em {seg} s"
                        : "muitas tentativas de login deste endereço: tente novamente em instantes"), ct);
            };
        });
        return services;
    }
}
