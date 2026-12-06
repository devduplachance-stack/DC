namespace DuplaChance.Ingestao.ApiFootball;

/// <summary>
/// Configuracao "ApiFootball:*". A chave (ApiKey) vem de user-secrets em dev e de env em producao
/// (ApiFootball__ApiKey); nunca de arquivo versionado.
/// </summary>
public sealed class ApiFootballOpcoes
{
    public const string Secao = "ApiFootball";

    public string BaseUrl { get; set; } = "https://v3.football.api-sports.io";

    /// <summary>Header x-apisports-key. Vazio = sem fonte real (fallback para o simulado).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Liga do API-Football (71 = Brasileirao Serie A).</summary>
    public int LigaId { get; set; } = 71;

    public int Season { get; set; } = 2026;

    /// <summary>Casa de referencia das odds. Null = escolhe uma de /odds/bookmakers (ver CasasPreferidas).</summary>
    public int? BookmakerId { get; set; }

    /// <summary>Quantos proximos jogos da liga pedir em /fixtures (parametro next).</summary>
    public int ProximosJogos { get; set; } = 10;

    /// <summary>Teto de paginas de /odds por atualizacao (10 jogos por pagina): protege a cota.</summary>
    public int MaxPaginasOdds { get; set; } = 3;

    /// <summary>
    /// Abaixo deste numero de requisicoes restantes no dia, a fonte real nao busca (fallback). Deixa
    /// folga para conferencias manuais e para o resto do dia.
    /// </summary>
    public int CotaMinimaDiaria { get; set; } = 10;

    public int TimeoutSegundos { get; set; } = 20;

    /// <summary>Fuso pedido ao /fixtures (as datas voltam com o offset dele; o DateTimeOffset guarda o instante).</summary>
    public string Fuso { get; set; } = "America/Sao_Paulo";
}
