using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao;

/// <summary>Cache de borda (CDN da Vercel) dos GETs publicos e nao personalizados (secao "CacheBorda").</summary>
public sealed class CacheBordaOpcoes
{
    public const string Secao = "CacheBorda";

    /// <summary>Quanto a CDN serve sem perguntar a API. 0 desliga (as rotas voltam a no-store).</summary>
    public int SMaxAgeSegundos { get; set; } = 30;

    /// <summary>Depois disso, quanto a CDN ainda serve o antigo enquanto revalida em segundo plano.</summary>
    public int StaleWhileRevalidateSegundos { get; set; } = 60;
}

/// <summary>
/// Cache-Control das rotas cacheaveis na borda: "public, s-maxage=30, stale-while-revalidate=60" (s-maxage: so a CDN
/// guarda; o navegador revalida). So dados publicos e iguais para todos: vitrine, catalogo, busca, sugerida e o
/// /precos SEM jogo ao vivo. Odd pre-jogo levemente velha na tela e segura: o aceite revalida pela versao e recusa
/// ("odd mudou"), nunca aceita errado. Ao vivo, SSE, bilhete, conta, apostas e gestao: no-store (padrao do Program).
/// </summary>
public static class CacheBorda
{
    /// <summary>A rota pode ser guardada na borda; o handler ainda pode recusar (ex.: /precos com jogo ao vivo).</summary>
    public static RouteHandlerBuilder CacheavelNaBorda(this RouteHandlerBuilder rota)
        => rota.AddEndpointFilter(async (contexto, next) =>
        {
            var http = contexto.HttpContext;
            http.Response.OnStarting(() =>
            {
                var r = http.Response;
                if (r.StatusCode is >= 200 and < 300 && string.IsNullOrEmpty(r.Headers.CacheControl)
                    && HttpMethods.IsGet(http.Request.Method) && Valor(http) is { } valor)
                    r.Headers.CacheControl = valor;
                return Task.CompletedTask;
            });
            return await next(contexto);
        });

    /// <summary>Marca a resposta como NAO cacheavel (dado ao vivo): o filtro respeita o que ja estiver definido.</summary>
    public static void NaoGuardar(HttpContext http) => http.Response.Headers.CacheControl = "no-store";

    private static string? Valor(HttpContext http)
    {
        var o = http.RequestServices.GetRequiredService<IOptionsMonitor<CacheBordaOpcoes>>().CurrentValue;
        return o.SMaxAgeSegundos <= 0
            ? null
            : $"public, s-maxage={o.SMaxAgeSegundos}, stale-while-revalidate={Math.Max(0, o.StaleWhileRevalidateSegundos)}";
    }
}
