namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>
/// Configuracao "Feed:OddsApiIo:*" da fonte odds-api.io v3 (Feed:Fonte=oddsapiio). So a chave (ApiKey)
/// e segredo: env/Secret Manager em producao (Feed__OddsApiIo__ApiKey), user-secrets em dev; nunca de
/// arquivo versionado. Sem chave a fonte nem chama a API (cai no simulado, como as outras).
/// O resto tem default aqui e pode ser sobrescrito no appsettings/env.
/// </summary>
public sealed class OddsApiIoOpcoes
{
    public const string Secao = "Feed:OddsApiIo";

    public string BaseApi { get; set; } = "https://api.odds-api.io/v3";

    /// <summary>Query param apiKey. Vai na URL: a query nunca e logada (OddsApiIoClient.RotaSemQuery, HttpClient sem loggers).</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Casas pedidas em /odds/multi (parametro bookmakers, nomes exatos de /bookmakers, max 30). O plano
    /// limita quantas a conta pode selecionar (Solo 2, Starter 5...). "ON Sharp" so entra na hierarquia
    /// se estiver aqui (e na selecao da conta).
    /// </summary>
    public string Bookmakers { get; set; } = "Bet365,Betfair Exchange";

    /// <summary>
    /// Ao vivo pelo WebSocket (wss://api.odds-api.io/v3/ws; add-on pago, 2x o preco do REST). false (padrao) = so
    /// pre-jogo por REST. true = UMA conexao (OddsApiIoAoVivo) com channels=odds,scores,status e status=live; o
    /// pre-jogo segue pelo REST.
    /// </summary>
    public bool WebSocket { get; set; }

    public string BaseWs { get; set; } = "wss://api.odds-api.io/v3/ws";

    /// <summary>Backoff de reconexao do WebSocket: inicial e teto (o teto respeita "1 conexao nova/min" de quem reconecta sem parar).</summary>
    public double ReconexaoInicialSegundos { get; set; } = 2;

    public double ReconexaoMaximaSegundos { get; set; } = 60;

    /// <summary>A cada quanto rebuscar placar/status dos jogos acompanhados por GET /events (score/status nao sao replayados).</summary>
    public int VarreduraAoVivoSegundos { get; set; } = 300;

    /// <summary>
    /// Mercados por esporte (slug do odds-api.io -> nomes exatos de /markets, separados por virgula, max
    /// 40). A chave tambem diz QUAIS esportes buscar; "tennis" so com Feed:Tenis:Habilitado. Sem default
    /// aqui (o binder acrescentaria ao dicionario): ver <see cref="MercadosPadrao"/> e <see cref="MercadosAtivos"/>.
    /// Escanteios/cartoes ("Corners Totals/Spread", "Bookings Totals/Spread") e "Player Props" so viram mercado
    /// com <see cref="LiquidacaoExterna"/> (o placar nao os liquida; quem liquida e o POST /settlements/grade);
    /// props ainda exigem <see cref="Props"/>.
    /// </summary>
    public Dictionary<string, string> Mercados { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static readonly IReadOnlyDictionary<string, string> MercadosPadrao = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [SportsOddsApiIo.Futebol] = "ML,Double Chance,Both Teams To Score,Totals,Spread",
        [SportsOddsApiIo.Basquete] = "ML,Totals,Spread",
        [SportsOddsApiIo.FutebolAmericano] = "ML,Totals,Spread",
        [SportsOddsApiIo.Tenis] = "ML,Totals (Games),Spread (Games)",
    };

    /// <summary>Cauda longa acrescentada aos padrao com LiquidacaoExterna (futebol) e Props (basquete/NFL).</summary>
    public const string MercadosEscanteiosCartoes = "Corners Totals,Corners Spread,Bookings Totals,Bookings Spread";
    public const string MercadoProps = "Player Props";

    /// <summary>Mercados configurados (sem vazios) ou, se nenhum, os padrao (+ cauda longa liquidavel por fora).</summary>
    public IReadOnlyDictionary<string, string> MercadosAtivos()
    {
        var conf = (Mercados ?? new()).Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key.Trim(), kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);
        if (conf.Count > 0) return conf;
        var padrao = new Dictionary<string, string>(MercadosPadrao, StringComparer.OrdinalIgnoreCase);
        if (LiquidacaoExterna)
            padrao[SportsOddsApiIo.Futebol] += "," + MercadosEscanteiosCartoes;
        if (LiquidacaoExterna && Props)
            foreach (var esporte in new[] { SportsOddsApiIo.Basquete, SportsOddsApiIo.FutebolAmericano })
                padrao[esporte] += "," + MercadoProps;
        return padrao;
    }

    /// <summary>
    /// Cauda longa (escanteios, cartoes, props) liquidada pelo POST /settlements/grade (ILiquidacaoExternaPort).
    /// Padrao true com oddsapiio. false = esses mercados nem sao ofertados (nada que so o gerente liquidaria).
    /// Mercados de placar (1x2, DC, ambas, totais, handicap, vencedor) seguem SEMPRE no motor interno.
    /// </summary>
    public bool LiquidacaoExterna { get; set; } = true;

    /// <summary>Player Props (basquete/NFL; o grade nao liquida prop de futebol). Padrao false (desligado).</summary>
    public bool Props { get; set; }

    /// <summary>Intervalo do polling pre-jogo (job periodico). Minimo 1 min. Ver o orcamento em DEPLOY.md.</summary>
    public TimeSpan IntervaloPreJogo { get; set; } = TimeSpan.FromMinutes(5);


    /// <summary>Requisicoes por hora do plano (x-ratelimit-limit; pagos: 5000). Acima da estimativa por ciclo: log de aviso.</summary>
    public int OrcamentoRequisicoesHora { get; set; } = 5000;

    /// <summary>Com x-ratelimit-remaining abaixo disto, a rodada para de pedir odds (o resto fica para o proximo ciclo).</summary>
    public int ReservaRequisicoes { get; set; } = 250;

    /// <summary>Janela de eventos pre-jogo em /events (from=agora, to=agora+dias).</summary>
    public int JanelaDias { get; set; } = 7;

    /// <summary>limit por pagina em /events (max 5000); pagina cheia = pede a proxima com skip.</summary>
    public int EventosPorPagina { get; set; } = 1000;

    public int MaxPaginasEventos { get; set; } = 5;

    /// <summary>Quantas linhas de Total/Handicap por jogo (as mais proximas da principal), como TheOddsApi:LinhasTotais.</summary>
    public int LinhasTotais { get; set; } = 3;

    /// <summary>
    /// Odd mais velha que isto (updatedAt do mercado) nao e preco valido: a casa cai para o proximo nivel
    /// da hierarquia. Mercado sem updatedAt tambem nao vale.
    /// </summary>
    public int MaxIdadeOddMinutos { get; set; } = 60;

    /// <summary>Ao vivo (WebSocket): odd mais velha que isto nao e preco valido (o mercado fecha ate a proxima atualizacao).</summary>
    public int MaxIdadeOddAoVivoSegundos { get; set; } = 180;

    /// <summary>Casa "degraded" em /bookmakers: false (padrao) = tratada como velha (nao ancora preco). "down" nunca vale.</summary>
    public bool AceitarCasaDegradada { get; set; }

    /// <summary>
    /// Override do mapa de ligas: slug do odds-api.io -> sport_key da casa (o do catalogo LigasTheOddsApi,
    /// ex.: "brazil-brasileiro-serie-a": "soccer_brazil_campeonato"). Vale sobre o mapa embutido.
    /// </summary>
    public Dictionary<string, string> Ligas { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Por quanto tempo o /leagues de cada esporte vale antes de ser pedido de novo.</summary>
    public int CacheLigasHoras { get; set; } = 24;

    public ReferenciaOpcoes Referencia { get; set; } = new();

    public int TimeoutSegundos { get; set; } = 10;

    /// <summary>Tentativas por requisicao em 429/5xx/falha de rede (backoff exponencial; 429 respeita Retry-After).</summary>
    public int MaxTentativas { get; set; } = 3;

    public double BackoffInicialSegundos { get; set; } = 1;

    public double BackoffMaximoSegundos { get; set; } = 30;

    public IReadOnlyList<string> CasasPedidas()
        => (Bookmakers ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>
/// "Feed:OddsApiIo:Referencia": de onde sai a probabilidade sem vig de cada mercado. Ordem padrao:
/// sharp (ON Sharp) -> exchange (Betfair Exchange com preco liquido) -> mediana (>= MinCasasMediana casas)
/// -> unica (de-vig de uma casa, preferindo CasaUnica). O primeiro nivel que der referencia ancora.
/// </summary>
public sealed class ReferenciaOpcoes
{
    public const string NivelSharp = "sharp";
    public const string NivelExchange = "exchange";
    public const string NivelMediana = "mediana";
    public const string NivelUnica = "unica";

    /// <summary>Ordem dos niveis (sharp, exchange, mediana, unica). Vazio = a ordem padrao. Tirar um nivel = desliga-lo.</summary>
    public List<string> Hierarquia { get; set; } = [];

    public string CasaSharp { get; set; } = "ON Sharp";

    public string CasaExchange { get; set; } = "Betfair Exchange";

    /// <summary>Fallback de uma casa so. Ausente nesse mercado: a unica casa que sobrou.</summary>
    public string CasaUnica { get; set; } = "Bet365";

    public int MinCasasMediana { get; set; } = 2;

    /// <summary>Exchange so ancora com back E lay em todas as selecoes (mercado de dois lados).</summary>
    public bool ExigirLayExchange { get; set; } = true;

    /// <summary>Spread maximo do exchange por selecao: lay / back - 1 (0.05 = 5%). Acima: iliquido.</summary>
    public decimal SpreadMaximoExchange { get; set; } = 0.05m;

    /// <summary>Liquidez minima (depth, GBP) no melhor back de cada selecao; 0 = nao confere. Sem depth na resposta com minimo > 0: iliquido.</summary>
    public decimal LiquidezMinimaExchange { get; set; }

    public static readonly IReadOnlyList<string> OrdemPadrao = [NivelSharp, NivelExchange, NivelMediana, NivelUnica];

    /// <summary>Niveis na ordem configurada. Nome desconhecido: erro (config errada nao pode virar preco).</summary>
    public IReadOnlyList<NivelReferencia> Niveis()
    {
        var nomes = (Hierarquia ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim().ToLowerInvariant()).ToList();
        if (nomes.Count == 0) nomes = OrdemPadrao.ToList();
        return nomes.Distinct().Select(n => n switch
        {
            NivelSharp => NivelReferencia.Sharp,
            NivelExchange => NivelReferencia.Exchange,
            NivelMediana => NivelReferencia.Mediana,
            NivelUnica => NivelReferencia.Unica,
            _ => throw new InvalidOperationException(
                $"Feed:OddsApiIo:Referencia:Hierarquia: nivel '{n}' invalido. Use {string.Join(", ", OrdemPadrao)}."),
        }).ToList();
    }
}
