using System.Text.Json;

namespace DuplaChance.Api;

/// <summary>
/// Corpo do 400 de requisicao malformada (JSON invalido, campo que nao converte: data "102020-01-01", numero com letra,
/// parametro de query invalido). Mesmo formato dos erros de negocio: Codigo estavel, Motivo legivel e o Campo quando da
/// para saber (nome no JSON). Antes, esses 400 saiam sem corpo e o front so podia dizer "A API respondeu 400".
/// </summary>
public sealed record ErroRequisicao(string Codigo, string Motivo, string? Campo = null);

public static class ErrosDeRequisicao
{
    public const string CodigoRequisicaoInvalida = DuplaChance.Shared.Contracts.CodigosErro.RequisicaoInvalida;
    public const string MotivoGenerico = "Dados inválidos: confira os campos e tente de novo.";

    /// <summary>Mensagens dos campos que o usuario digita (o resto cai no generico).</summary>
    private static readonly Dictionary<string, string> MotivoPorCampo = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dataNascimento"] = "Data de nascimento inválida",
        ["valor"] = "Valor inválido",
        ["cpf"] = "CPF inválido",
    };

    /// <summary>Falha de binding vira excecao (em todo ambiente) para o middleware abaixo responder com corpo.</summary>
    public static IServiceCollection AddErrosDeRequisicao(this IServiceCollection services)
        => services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

    /// <summary>BadHttpRequestException (binding/JSON) -> status dela (400, 413...) com ErroRequisicao. Nunca a stack.</summary>
    public static IApplicationBuilder UseErrosDeRequisicao(this IApplicationBuilder app)
        => app.Use(async (http, next) =>
        {
            try
            {
                await next(http);
            }
            catch (BadHttpRequestException ex) when (!http.Response.HasStarted)
            {
                var campo = CampoDe(ex);
                http.Response.StatusCode = ex.StatusCode;
                await http.Response.WriteAsJsonAsync(new ErroRequisicao(
                    CodigoRequisicaoInvalida,
                    campo is not null && MotivoPorCampo.TryGetValue(campo, out var m) ? m : MotivoGenerico,
                    campo));
            }
        });

    /// <summary>
    /// Caminho do JsonException -> campo: "$.dataNascimento" -> "dataNascimento"; objeto aninhado mantem o caminho
    /// ("$.endereco.cep" -> "endereco.cep"); lista para no indice ("$.selecoes[0].odd" -> "selecoes").
    /// </summary>
    public static string? CampoDe(Exception ex)
    {
        for (var e = ex.InnerException; e is not null; e = e.InnerException)
            if (e is JsonException { Path: { Length: > 2 } path } && path.StartsWith("$.", StringComparison.Ordinal))
            {
                var resto = path[2..];
                var fim = resto.IndexOf('[');
                return fim < 0 ? resto : resto[..fim];
            }
        return null;
    }
}
