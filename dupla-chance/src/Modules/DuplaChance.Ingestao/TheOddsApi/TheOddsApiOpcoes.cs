namespace DuplaChance.Ingestao.TheOddsApi;

/// <summary>
/// Configuracao "TheOddsApi:*". So a chave (ApiKey) e segredo: user-secrets em dev
/// (TheOddsApi:ApiKey), env em producao (TheOddsApi__ApiKey); nunca de arquivo versionado.
/// O resto tem default aqui e pode ser sobrescrito no appsettings.
/// </summary>
public sealed class TheOddsApiOpcoes
{
    public const string Secao = "TheOddsApi";

    public string BaseApi { get; set; } = "https://api.the-odds-api.com/v4";

    /// <summary>
    /// Query param apiKey. Vazio = sem fonte real (fallback para o simulado). Como vai na URL, a
    /// query nunca e logada (ver TheOddsApiClient.RotaSemQuery e o HttpClient sem loggers).
    /// </summary>
    public string? ApiKey { get; set; }

    public const string SportPadrao = "soccer_brazil_campeonato";

    /// <summary>
    /// sport keys do provedor; cada uma custa 1 chamada a /odds por atualizacao. Nada configurado =
    /// [SportPadrao] (ver SportsAtivos). Sem default aqui: o binder ACRESCENTA a lista existente.
    /// </summary>
    public List<string> Sports { get; set; } = [];

    /// <summary>Sports configurados (sem vazios e repetidos) ou, se nenhum, o padrao.</summary>
    public IReadOnlyList<string> SportsAtivos()
    {
        var sports = (Sports ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return sports.Count > 0 ? sports : [SportPadrao];
    }

    public string Regions { get; set; } = "eu";

    /// <summary>h2h (Resultado final + Dupla chance derivada) e totals (Total de gols). Custo = mercados x regioes.</summary>
    public string Markets { get; set; } = "h2h,totals";

    public string OddsFormat { get; set; } = "decimal";

    /// <summary>
    /// Quantas linhas de Total de gols (Over/Under) gerar por jogo: as N mais proximas de 2.5 (ex.: 1.5,
    /// 2.5, 3.5), cada uma um mercado. Sai da mesma resposta de "totals": nao custa credito.
    /// </summary>
    public int LinhasTotais { get; set; } = TheOddsApiMapeador.LinhasTotaisPadrao;

    /// <summary>Casa de referencia (ex.: "pinnacle"). Vazio = a 1a casa de cada evento.</summary>
    public string? BookmakerKey { get; set; }

    public int TimeoutSegundos { get; set; } = 10;
}
