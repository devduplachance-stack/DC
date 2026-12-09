using System.Globalization;
using DuplaChance.Ingestao.Escudos;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao.TheOddsApi;

/// <summary>
/// Lote mapeado de uma fonte The Odds API, com os mercados que a casa DERIVOU (nao vieram do
/// provedor: hoje a Dupla chance, calculada do h2h). A marca e interna da Ingestao; o dominio do
/// Shared nao ganha campo.
/// </summary>
public sealed record LoteTheOddsApi(LoteOdds Lote, IReadOnlySet<MarketId> Derivados);

/// <summary>
/// DTO da The Odds API v4 -> dominio da casa (Fixture, Market, Selection, Price). Funcoes puras: sem
/// HTTP, sem banco, sem relogio (o "agora" vem de fora). Ids seguem o feed simulado
/// ({jogo}:{mercado}:{selecao}) com o jogo "oa-{eventId}", para o front e o book tratarem as fontes igual.
/// Mercados: h2h -> "1x2"; Dupla chance derivada do h2h; totals -> um "total_gols_{linha}" por linha,
/// nas N linhas mais proximas de 2.5 (TheOddsApi:LinhasTotais), em ordem crescente de linha. Ambas marcam: nao produzido por esta fonte.
/// A odd do feed e REFERENCIA: quem decide o que a casa aceita continua sendo o RiskEvaluator.
/// </summary>
public static class TheOddsApiMapeador
{
    public const string PrefixoJogo = "oa-";
    public const string PrefixoCompeticao = "the-odds-api:";
    public const string MercadoH2h = "h2h";
    public const string MercadoTotals = "totals";
    public const string Empate = "Draw";
    public const string Mais = "Over";
    public const string Menos = "Under";
    public const decimal LinhaAlvoTotalGols = 2.5m;
    public const int LinhasTotaisPadrao = 3;

    public static FixtureId IdJogo(string eventId) => new($"{PrefixoJogo}{eventId}");

    /// <summary>Id do evento de volta, a partir do id da casa ("oa-abc" -> "abc").</summary>
    public static string? IdEvento(FixtureId jogo)
        => jogo.Value.StartsWith(PrefixoJogo, StringComparison.Ordinal) && jogo.Value.Length > PrefixoJogo.Length
            ? jogo.Value[PrefixoJogo.Length..]
            : null;

    /// <summary>
    /// Evento -> Fixture. Inicio = commence_time (a aceitacao recusa aposta em jogo ja iniciado por ele).
    /// Escudos pela propria API (/api/escudos/{slug}, cache sob demanda). Liga, pais e badge da liga
    /// vem do mapa LigasTheOddsApi (sport fora do mapa: null, "Outros jogos" no front). Rodada, estadio e
    /// arbitro o provedor nao traz: null. Status sempre Scheduled: o book fecha os mercados no inicio.
    /// </summary>
    public static Fixture MapearJogo(OaEvento e, string sport)
    {
        var sportKey = e.SportKey ?? sport;
        var liga = LigasTheOddsApi.DoSport(sportKey);
        return new Fixture(
            IdJogo(e.Id),
            $"{PrefixoCompeticao}{sportKey}",
            e.HomeTeam,
            e.AwayTeam,
            e.CommenceTime,
            FixtureStatus.Scheduled,
            Liga: liga?.Nome,
            Pais: liga?.Pais,
            LigaLogoUrl: SlugEscudo.UrlLiga(liga?.Slug),
            MandanteLogoUrl: SlugEscudo.Url(e.HomeTeam),
            VisitanteLogoUrl: SlugEscudo.Url(e.AwayTeam));
    }

    /// <summary>A casa de referencia do evento: BookmakerKey (se configurada) ou a 1a da lista. Null = sem odds dela.</summary>
    public static OaBookmaker? EscolherCasa(OaEvento e, string? bookmakerKey)
    {
        if (e.Bookmakers is not { Count: > 0 } casas) return null;
        return string.IsNullOrWhiteSpace(bookmakerKey)
            ? casas[0]
            : casas.FirstOrDefault(c => string.Equals(c.Key, bookmakerKey.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Monta o lote de um sport: so os eventos que tem ao menos um mercado da casa escolhida (evento
    /// sem odds dela fica fora da vitrine). Eventos repetidos (mesmo id) entram uma vez.
    /// </summary>
    public static LoteTheOddsApi MontarLote(
        IReadOnlyList<OaEvento> eventos, string sport, string? bookmakerKey, DateTimeOffset agora,
        int linhasTotais = LinhasTotaisPadrao)
    {
        var jogos = new List<Fixture>();
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        var derivados = new HashSet<MarketId>();
        var incluidos = new HashSet<string>(StringComparer.Ordinal);

        foreach (var e in eventos)
        {
            if (string.IsNullOrWhiteSpace(e.Id) || !incluidos.Add(e.Id)) continue;
            if (EscolherCasa(e, bookmakerKey) is not { } casa) continue;

            var jogo = MapearJogo(e, sport);
            var antes = mercados.Count;
            MapearMercados(jogo, casa, agora, mercados, selecoes, precos, derivados, linhasTotais);
            if (mercados.Count > antes)
                jogos.Add(jogo);
        }

        return new LoteTheOddsApi(new LoteOdds(jogos, mercados, selecoes, precos), derivados);
    }

    /// <summary>
    /// Mercados de um jogo a partir dos markets da casa. Mercado so entra completo (todas as selecoes
    /// com odd valida); faltando uma, fica de fora (na duvida, indisponivel).
    /// Versao do preco = last_update do mercado (ou da casa) em segundos Unix; sem ele, o "agora".
    /// </summary>
    public static void MapearMercados(
        Fixture jogo, OaBookmaker casa, DateTimeOffset agora,
        List<Market> mercados, List<Selection> selecoes, List<Price> precos, ISet<MarketId> derivados,
        int linhasTotais = LinhasTotaisPadrao)
    {
        if (casa.Markets is null) return;
        string m = jogo.Mandante, v = jogo.Visitante;

        OaMercado? Mercado(string chave)
            => casa.Markets.FirstOrDefault(x => string.Equals(x.Key, chave, StringComparison.OrdinalIgnoreCase));

        MarketId Adicionar(string tipo, string nome, DateTimeOffset asOf, params (string Id, string Rotulo, decimal Odd)[] opcoes)
        {
            var mercadoId = new MarketId($"{jogo.Id.Value}:{tipo}");
            mercados.Add(new Market(mercadoId, jogo.Id, tipo, nome, PriceState.Open));
            foreach (var o in opcoes)
            {
                var selecaoId = new SelectionId($"{mercadoId.Value}:{o.Id}");
                selecoes.Add(new Selection(selecaoId, mercadoId, o.Rotulo));
                precos.Add(new Price(selecaoId, o.Odd, PriceState.Open, asOf.ToUnixTimeSeconds(), asOf));
            }
            return mercadoId;
        }

        // h2h -> Resultado final e, com os 3 precos da mesma casa, Dupla chance derivada.
        if (Mercado(MercadoH2h) is { } h2h
            && Preco(h2h, m) is { } p1 && Preco(h2h, Empate) is { } pX && Preco(h2h, v) is { } p2)
        {
            var asOf = h2h.LastUpdate ?? casa.LastUpdate ?? agora;
            Adicionar("1x2", "Resultado final", asOf,
                ("casa", m, p1), ("empate", "Empate", pX), ("fora", v, p2));

            var (dc1X, dc12, dcX2) = DuplaChance(p1, pX, p2);
            derivados.Add(Adicionar("dupla_chance", "Dupla chance", asOf,
                ("1x", $"{m} ou empate", dc1X), ("12", $"{m} ou {v}", dc12), ("x2", $"Empate ou {v}", dcX2)));
        }

        // totals -> um Total de gols por linha (point): as N mais proximas de 2.5 com Over e Under
        // validos, em ordem crescente (1.5, 2.5, 3.5). Mesma resposta da API: nenhum credito a mais.
        if (Mercado(MercadoTotals) is { } totals)
        {
            var asOf = totals.LastUpdate ?? casa.LastUpdate ?? agora;
            foreach (var (linha, mais, menos) in LinhasMaisProximas(totals, linhasTotais))
            {
                var l = linha.ToString("0.0#", CultureInfo.InvariantCulture);
                Adicionar($"total_gols_{l}", $"Total de gols {l}", asOf,
                    ("mais", $"Mais de {l}", mais), ("menos", $"Menos de {l}", menos));
            }
        }
    }

    /// <summary>
    /// Dupla chance a partir do 1X2 da MESMA casa: p = 1/price (com a margem dela);
    /// 1X = 1/(p1+pX), 12 = 1/(p1+p2), X2 = 1/(pX+p2). Arredonda a 2 casas, minimo 1.01.
    /// </summary>
    public static (decimal Casa1X, decimal Casa12, decimal X2) DuplaChance(decimal odd1, decimal oddX, decimal odd2)
    {
        decimal p1 = 1m / odd1, pX = 1m / oddX, p2 = 1m / odd2;
        static decimal Odd(decimal p) => Math.Max(1.01m, Math.Round(1m / p, 2));
        return (Odd(p1 + pX), Odd(p1 + p2), Odd(pX + p2));
    }

    /// <summary>
    /// Entre as linhas com Over E Under validos, as `quantidade` mais proximas de 2.5 (empate de
    /// distancia: a menor primeiro), devolvidas em ORDEM CRESCENTE de linha. quantidade &lt; 1 vale 1.
    /// Vazio se nenhuma linha estiver completa.
    /// </summary>
    public static IReadOnlyList<(decimal Linha, decimal Mais, decimal Menos)> LinhasMaisProximas(OaMercado totals, int quantidade)
    {
        if (totals.Outcomes is null) return [];
        return totals.Outcomes
            .Where(o => o.Point is not null)
            .GroupBy(o => o.Point!.Value)
            .Select(g => (Linha: g.Key, Mais: PrecoDe(g, Mais), Menos: PrecoDe(g, Menos)))
            .Where(x => x.Mais is not null && x.Menos is not null)
            .OrderBy(x => Math.Abs(x.Linha - LinhaAlvoTotalGols))
            .ThenBy(x => x.Linha)
            .Take(Math.Max(1, quantidade))
            .OrderBy(x => x.Linha)
            .Select(x => (x.Linha, x.Mais!.Value, x.Menos!.Value))
            .ToList();
    }

    private static decimal? Preco(OaMercado mercado, string nome) => PrecoDe(mercado.Outcomes ?? [], nome);

    /// <summary>Preco do outcome pelo nome (sem caixa/espacos); so odd valida (> 1).</summary>
    private static decimal? PrecoDe(IEnumerable<OaOutcome> outcomes, string nome)
    {
        var o = outcomes.FirstOrDefault(x => string.Equals(x.Name?.Trim(), nome.Trim(), StringComparison.OrdinalIgnoreCase));
        return o is not null && o.Price > 1m ? o.Price : null;
    }
}
