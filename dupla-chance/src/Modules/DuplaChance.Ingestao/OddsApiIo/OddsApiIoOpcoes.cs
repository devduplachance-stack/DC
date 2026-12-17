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

    /// <summary>
    /// Minimo entre duas aberturas de conexao do WebSocket (o odds-api.io aceita 1 conexao nova/min; mais que isso
    /// = HTTP 429). Vale para toda reconexao (queda, resync, 1000/1012): o backoff de <see cref="ReconexaoInicialSegundos"/>
    /// so cresce a partir dai. Minimo 60.
    /// </summary>
    public double IntervaloMinimoConexaoSegundos { get; set; } = 60;

    /// <summary>
    /// Mercados pedidos no WebSocket (filtro markets): os principais do ao vivo, separados por virgula, cruzados com os
    /// mercados ativos dos esportes (ver <see cref="MercadosAtivos"/>; max 40). A cauda pre-jogo (escanteios, cartoes,
    /// props, tempos) nao vai para o ao vivo. Vazio = todos os ativos.
    /// </summary>
    public string MercadosAoVivo { get; set; } = MercadosAoVivoPadrao;

    public const string MercadosAoVivoPadrao =
        "ML,Double Chance,Both Teams To Score,Totals,Spread,European Handicap,Totals (Games),Spread (Games)";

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
        // Double Chance nativa: so sanity-check (a DC publicada sai do 1x2 justo). Mercados de gols derivados (placar
        // exato, total do time, par/impar...) saem do MODELO, nao sao pedidos. Sem Player Props; "Bet365 (no latency)" nao e pedida.
        [SportsOddsApiIo.Futebol] = "ML,Double Chance,Both Teams To Score,Totals,Spread,European Handicap",
        [SportsOddsApiIo.Basquete] = "ML,Totals,Spread",
        [SportsOddsApiIo.FutebolAmericano] = "ML,Totals,Spread",
        [SportsOddsApiIo.Tenis] = "ML,Totals (Games),Spread (Games)",
    };

    /// <summary>Cauda longa acrescentada aos padrao com LiquidacaoExterna (futebol) e Props (basquete/NFL).</summary>
    public const string MercadosEscanteiosCartoes = "Corners Totals,Corners Spread,Bookings Totals,Bookings Spread";

    /// <summary>Mercados de tempo + 1o/ultimo a marcar (futebol): so com LiquidacaoExterna (o placar final nao os decide).</summary>
    public const string MercadosTempo = "ML HT,Totals HT,ML 2H,Totals 2H,Both Teams To Score HT,Half Time / Full Time";
    public const string MercadoProps = "Player Props";

    /// <summary>Sem LiquidacaoExterna, o modelo de tempos ainda le estes do feed (calibracao do 1o tempo e referencia sharp).</summary>
    public const string MercadosTempoModeloFeed = "ML HT,Totals HT,ML 2H,Totals 2H,Both Teams To Score HT";

    /// <summary>Mercados configurados (sem vazios) ou, se nenhum, os padrao (+ cauda longa liquidavel por fora).</summary>
    public IReadOnlyDictionary<string, string> MercadosAtivos()
    {
        var conf = (Mercados ?? new()).Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key.Trim(), kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);
        if (conf.Count > 0) return conf;
        var padrao = new Dictionary<string, string>(MercadosPadrao, StringComparer.OrdinalIgnoreCase);
        if (LiquidacaoExterna)
            padrao[SportsOddsApiIo.Futebol] += "," + MercadosEscanteiosCartoes + "," + MercadosTempo;
        else if (MercadosModelo && MercadosTempoModelo)
            padrao[SportsOddsApiIo.Futebol] += "," + MercadosTempoModeloFeed; // calibra a divisao 1o/2o tempo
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

    /// <summary>Quantas linhas de Total/Handicap por jogo (as mais proximas da principal), como TheOddsApi:LinhasTotais.
    /// Vale ao vivo e nos outros esportes; no futebol PRE-JOGO valem as linhas principais abaixo.</summary>
    public int LinhasTotais { get; set; } = 3;

    /// <summary>Futebol pre-jogo: linhas de Total de gols publicadas (as que tiverem referencia). Vazio = LinhasTotais.</summary>
    public string LinhasTotaisPreJogo { get; set; } = "1.5,2.5,3.5,4.5";

    /// <summary>Futebol pre-jogo: linhas de handicap asiatico (do mandante) publicadas. Linhas de quarto ficam
    /// fora da pre-jogo (o Criar Aposta precifica pelo modelo; ao vivo seguem as N mais proximas). Vazio = LinhasTotais.</summary>
    public string LinhasHandicapPreJogo { get; set; } = "-2,-1.5,-1,-0.5,0,0.5,1,1.5,2";

    /// <summary>
    /// Futebol pre-jogo: mercados de gols derivados do MODELO (Dixon-Coles calibrado no 1x2 justo + totais .5): empate
    /// anula (do 1x2), placar exato, total do time, sem sofrer gol, par/impar, gols exatos, faixa, margem de vitoria,
    /// quais times marcam e, com LiquidacaoExterna, 1o/ultimo time a marcar. Com o exchange iliquido (varejo), Ambas
    /// marcam e Total de gols .5 tambem caem para o modelo quando o 1x2 e sharp.
    /// </summary>
    public bool MercadosModelo { get; set; } = true;

    /// <summary>Linhas de total de gols de CADA time (total_casa_/total_fora_) pelo modelo.</summary>
    public string LinhasTotalTime { get; set; } = "0.5,1.5,2.5";

    /// <summary>
    /// Futebol pre-jogo, com MercadosModelo: mercados de tempo e combinados pelo modelo dividido em 1o/2o tempo (total, 1x2,
    /// dupla chance, ambas marcam, total por time, par/impar e 1o a marcar do 1o tempo; total, 1x2 e par/impar do 2o tempo;
    /// gol/time marcando nos dois tempos, menos de L em cada tempo, tempo com mais gols; 1x2 + total). Liquidados pelo
    /// placar de cada periodo (intervalo + final). false = so os de tempo cotados pelo feed (com LiquidacaoExterna).
    /// </summary>
    public bool MercadosTempoModelo { get; set; } = true;

    /// <summary>Fracao dos gols esperados no 1o tempo quando o feed nao traz linha de total do 1o tempo (0.30..0.60).</summary>
    public double FracaoGolsPrimeiroTempo { get; set; } = 0.45;

    /// <summary>Linhas (.5) de total de gols de cada tempo pelo modelo.</summary>
    public string LinhasTotaisTempo { get; set; } = "0.5,1.5,2.5";

    /// <summary>Linhas (.5) de total de gols de cada time no 1o tempo pelo modelo.</summary>
    public string LinhasTotalTimeTempo { get; set; } = "0.5,1.5";

    /// <summary>Linhas (.5) do "menos de L gols em cada tempo".</summary>
    public string LinhasMenosAmbosTempos { get; set; } = "1.5";

    /// <summary>Linhas (.5) do 1x2 + total combinado (resultado_total_{L}).</summary>
    public string LinhasResultadoTotal { get; set; } = "1.5,2.5,3.5";

    public static IReadOnlyList<decimal> ListaDeLinhas(string? texto)
        => (texto ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => decimal.TryParse(x, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var l) ? l : (decimal?)null)
            .Where(x => x is not null).Select(x => x!.Value).Distinct().ToList();

    /// <summary>
    /// PRE-JOGO (REST): teto de idade do updatedAt do mercado, em minutos. 0 (padrao) = sem teto: a presenca do mercado
    /// na resposta vale como preco atual. No feed real o updatedAt e a hora da ULTIMA MUDANCA de preco (nao uma
    /// confirmacao): mercado estavel fica horas/dias sem mudar e continua sendo o preco da casa; o corte antigo de
    /// 60 min descartava 1x2/totais/ambas marcam. Ao vivo vale MaxIdadeOddAoVivoSegundos.
    /// </summary>
    public int MaxIdadeOddPreJogoMinutos { get; set; }

    /// <summary>Substituida por MaxIdadeOddPreJogoMinutos (pre-jogo) e MaxIdadeOddAoVivoSegundos (ao vivo); ignorada.</summary>
    [Obsolete("Ignorada: pre-jogo usa MaxIdadeOddPreJogoMinutos (0 = sem teto); ao vivo, MaxIdadeOddAoVivoSegundos.")]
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

    /// <summary>
    /// Volume CASADO minimo no mercado/linha do exchange (orderBook.marketMatched, GBP) para ancorar como sharp;
    /// 0 = nao confere. Sem o volume na resposta com minimo &gt; 0: iliquido (desce para o proximo nivel).
    /// </summary>
    public decimal LiquidezMinimaExchange { get; set; } = 500m;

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
