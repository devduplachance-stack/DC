using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DuplaChance.Ingestao.Escudos;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao.ApiFootball;

/// <summary>
/// Ids dos tipos de aposta pre-jogo no API-Football. Os padroes sao os da documentacao v3; a fonte
/// confirma por /odds/bets (pelo nome) e o mapeamento tambem casa pelo nome da aposta.
/// </summary>
public sealed record IdsApostas(int ResultadoFinal = 1, int DuplaChance = 12, int AmbasMarcam = 8, int TotalGols = 5)
{
    public const string NomeResultadoFinal = "Match Winner";
    public const string NomeDuplaChance = "Double Chance";
    public const string NomeAmbasMarcam = "Both Teams Score";
    public const string NomeTotalGols = "Goals Over/Under";

    public static readonly IdsApostas Padrao = new();

    /// <summary>Resolve os ids pelo nome em /odds/bets; o que nao achar fica no padrao.</summary>
    public static IdsApostas DoCatalogo(IEnumerable<AfIdNome> tipos)
    {
        var porNome = tipos
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .GroupBy(t => t.Name!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        int Id(string nome, int padrao) => porNome.TryGetValue(nome, out var id) ? id : padrao;
        return new IdsApostas(
            Id(NomeResultadoFinal, Padrao.ResultadoFinal),
            Id(NomeDuplaChance, Padrao.DuplaChance),
            Id(NomeAmbasMarcam, Padrao.AmbasMarcam),
            Id(NomeTotalGols, Padrao.TotalGols));
    }
}

/// <summary>
/// DTO do API-Football -> dominio da casa (Fixture, Market, Selection, Price). Funcoes puras: sem
/// HTTP, sem banco, sem relogio (o "agora" vem de fora). Ids e tipos de mercado seguem o feed
/// simulado ({jogo}:{mercado}:{selecao}), para o front e o book tratarem as duas fontes igual.
/// A odd do feed e REFERENCIA: quem decide o que a casa aceita continua sendo o RiskEvaluator.
/// </summary>
public static partial class ApiFootballMapeador
{
    public const string PrefixoJogo = "af-";
    public const string LinhaTotalGols = "2.5";

    // ---------- jogo ----------

    public static FixtureId IdJogo(long fixtureId) => new($"{PrefixoJogo}{fixtureId}");

    /// <summary>Id do API-Football de volta, a partir do id da casa ("af-1234" -> 1234).</summary>
    public static long? IdApiFootball(FixtureId jogo)
        => jogo.Value.StartsWith(PrefixoJogo, StringComparison.Ordinal)
           && long.TryParse(jogo.Value.AsSpan(PrefixoJogo.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : null;

    public static Fixture MapearJogo(AfFixtureItem item)
    {
        var (arbitro, arbitroPais) = SepararArbitro(item.Fixture.Referee);
        return new Fixture(
            IdJogo(item.Fixture.Id),
            $"api-football:{item.League.Id}",
            item.Teams.Home.Name,
            item.Teams.Away.Name,
            item.Fixture.Date,
            MapearStatus(item.Fixture.Status?.Short),
            Liga: NomeLiga(item.League.Id, item.League.Name),
            Pais: NomePais(item.League.Country),
            Rodada: NomeRodada(item.League.Round),
            // Escudos pela propria API (cache sob demanda), nunca hotlink ao provedor; liga sem logo.
            LigaLogoUrl: null,
            MandanteLogoUrl: SlugEscudo.Url(item.Teams.Home.Name),
            VisitanteLogoUrl: SlugEscudo.Url(item.Teams.Away.Name),
            Estadio: Limpo(item.Fixture.Venue?.Name),
            Cidade: Limpo(item.Fixture.Venue?.City),
            Arbitro: arbitro,
            ArbitroPais: arbitroPais);
    }

    /// <summary>
    /// fixture.status.short -> FixtureStatus. Desconhecido vira Suspended (na duvida, fecha os mercados).
    /// </summary>
    public static FixtureStatus MapearStatus(string? curto) => curto?.Trim().ToUpperInvariant() switch
    {
        "NS" or "TBD" => FixtureStatus.Scheduled,
        "1H" or "HT" or "2H" or "ET" or "BT" or "P" or "LIVE" => FixtureStatus.Live,
        "FT" or "AET" or "PEN" => FixtureStatus.Finished,
        "PST" => FixtureStatus.Postponed,
        "CANC" or "ABD" or "AWD" or "WO" => FixtureStatus.Abandoned,
        _ => FixtureStatus.Suspended, // SUSP, INT e qualquer codigo novo
    };

    /// <summary>
    /// fixture.referee vem como "Nome, Pais" num texto so (ex.: "Anthony Taylor, England"). Corta na
    /// ultima virgula. Sem virgula: so o nome. Vazio/null: (null, null). O pais passa por NomePais.
    /// </summary>
    public static (string? Nome, string? Pais) SepararArbitro(string? referee)
    {
        var texto = Limpo(referee);
        if (texto is null) return (null, null);
        var virgula = texto.LastIndexOf(',');
        if (virgula < 0) return (texto, null);
        var nome = Limpo(texto[..virgula]);
        var pais = Limpo(texto[(virgula + 1)..]);
        return (nome, NomePais(pais));
    }

    // ---------- nomes de exibicao ----------

    private static readonly Dictionary<int, string> LigasPorId = new()
    {
        [71] = "Brasileirão Série A",
        [72] = "Brasileirão Série B",
        [73] = "Copa do Brasil",
        [13] = "Copa Libertadores",
        [11] = "Copa Sul-Americana",
    };

    private static readonly Dictionary<string, string> Paises = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Brazil"] = "Brasil",
        ["England"] = "Inglaterra",
        ["Spain"] = "Espanha",
        ["Italy"] = "Itália",
        ["Germany"] = "Alemanha",
        ["France"] = "França",
        ["Portugal"] = "Portugal",
        ["Argentina"] = "Argentina",
        ["Uruguay"] = "Uruguai",
        ["Netherlands"] = "Holanda",
        ["World"] = "Mundo",
    };

    /// <summary>league.name, com o nome de exibicao das ligas brasileiras (71 "Serie A" -> "Brasileirão Série A").</summary>
    public static string? NomeLiga(int ligaId, string? nome) => LigasPorId.GetValueOrDefault(ligaId) ?? Limpo(nome);

    /// <summary>Pais em portugues quando conhecido; senao, como veio.</summary>
    public static string? NomePais(string? pais)
    {
        var p = Limpo(pais);
        return p is null ? null : Paises.GetValueOrDefault(p) ?? p;
    }

    /// <summary>"Regular Season - 32" -> "Rodada 32"; outros formatos (mata-mata) ficam como vieram.</summary>
    public static string? NomeRodada(string? round)
    {
        var r = Limpo(round);
        if (r is null) return null;
        var m = RodadaRegular().Match(r);
        return m.Success ? $"Rodada {m.Groups[1].Value}" : r;
    }

    [GeneratedRegex(@"^Regular Season\s*-\s*(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RodadaRegular();

    // ---------- odds ----------

    /// <summary>
    /// Monta o lote: os proximos jogos que TEM odds (com os mercados mapeados) e os jogos so
    /// atualizados (status/placar de jogo que ja saiu do "next": entram sem mercado, para o book
    /// fechar os mercados deles). Jogo sem odds da casa escolhida fica de fora da vitrine.
    /// </summary>
    public static LoteOdds MontarLote(
        IReadOnlyList<AfFixtureItem> proximos,
        IReadOnlyList<AfOddsItem> odds,
        IReadOnlyList<AfFixtureItem> atualizados,
        int bookmakerId,
        IdsApostas ids,
        DateTimeOffset agora)
    {
        var oddsPorJogo = odds
            .GroupBy(o => o.Fixture.Id)
            .ToDictionary(g => g.Key, g => g.Last());

        var jogos = new List<Fixture>();
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        var incluidos = new HashSet<long>();

        foreach (var item in proximos)
        {
            if (!incluidos.Add(item.Fixture.Id)) continue;
            if (!oddsPorJogo.TryGetValue(item.Fixture.Id, out var o)) continue;

            var jogo = MapearJogo(item);
            var antes = mercados.Count;
            MapearMercados(jogo, o, bookmakerId, ids, agora, mercados, selecoes, precos);
            if (mercados.Count > antes)
                jogos.Add(jogo);
        }

        foreach (var item in atualizados)
        {
            if (incluidos.Add(item.Fixture.Id))
                jogos.Add(MapearJogo(item));
        }

        return new LoteOdds(jogos, mercados, selecoes, precos);
    }

    /// <summary>
    /// Mercados de um jogo a partir das bets da casa escolhida. Mercado so entra completo (todas as
    /// selecoes com odd valida); faltando uma, fica de fora (na duvida, indisponivel).
    /// Versao do preco = instante "update" do feed em segundos Unix (sobe a cada mudanca do provedor).
    /// </summary>
    public static void MapearMercados(
        Fixture jogo, AfOddsItem odds, int bookmakerId, IdsApostas ids, DateTimeOffset agora,
        List<Market> mercados, List<Selection> selecoes, List<Price> precos)
    {
        var casa = odds.Bookmakers?.FirstOrDefault(b => b.Id == bookmakerId);
        if (casa?.Bets is null) return;

        var asOf = odds.Update ?? agora;
        var versao = asOf.ToUnixTimeSeconds();
        string m = jogo.Mandante, v = jogo.Visitante;

        AfBet? Aposta(int id, string nome)
            => casa.Bets.FirstOrDefault(b => string.Equals(b.Name?.Trim(), nome, StringComparison.OrdinalIgnoreCase))
               ?? casa.Bets.FirstOrDefault(b => b.Id == id);

        void Mercado(AfBet? aposta, string tipo, string nome, params (string Valor, string Id, string Rotulo)[] opcoes)
        {
            if (aposta?.Values is null) return;
            var odd = new List<decimal>(opcoes.Length);
            foreach (var op in opcoes)
            {
                var valor = aposta.Values.FirstOrDefault(x => string.Equals(Texto(x.Value), op.Valor, StringComparison.OrdinalIgnoreCase));
                if (valor is null || !TentarOdd(valor.Odd, out var o)) return; // incompleto: fora
                odd.Add(o);
            }

            var mercadoId = new MarketId($"{jogo.Id.Value}:{tipo}");
            mercados.Add(new Market(mercadoId, jogo.Id, tipo, nome, PriceState.Open));
            for (var i = 0; i < opcoes.Length; i++)
            {
                var selecaoId = new SelectionId($"{mercadoId.Value}:{opcoes[i].Id}");
                selecoes.Add(new Selection(selecaoId, mercadoId, opcoes[i].Rotulo));
                precos.Add(new Price(selecaoId, odd[i], PriceState.Open, versao, asOf));
            }
        }

        Mercado(Aposta(ids.ResultadoFinal, IdsApostas.NomeResultadoFinal), "1x2", "Resultado final",
            ("Home", "casa", m), ("Draw", "empate", "Empate"), ("Away", "fora", v));
        Mercado(Aposta(ids.DuplaChance, IdsApostas.NomeDuplaChance), "dupla_chance", "Dupla chance",
            ("Home/Draw", "1x", $"{m} ou empate"), ("Home/Away", "12", $"{m} ou {v}"), ("Draw/Away", "x2", $"Empate ou {v}"));
        Mercado(Aposta(ids.AmbasMarcam, IdsApostas.NomeAmbasMarcam), "ambas_marcam", "Ambas marcam",
            ("Yes", "sim", "Sim"), ("No", "nao", "Não"));
        Mercado(Aposta(ids.TotalGols, IdsApostas.NomeTotalGols), $"total_gols_{LinhaTotalGols}", $"Total de gols {LinhaTotalGols}",
            ($"Over {LinhaTotalGols}", "mais", $"Mais de {LinhaTotalGols}"), ($"Under {LinhaTotalGols}", "menos", $"Menos de {LinhaTotalGols}"));
    }

    /// <summary>Odd valida: numero (ponto decimal) maior que 1.</summary>
    private static bool TentarOdd(string? texto, out decimal odd)
        => decimal.TryParse(texto, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out odd) && odd > 1m;

    private static string? Texto(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString()?.Trim(),
        JsonValueKind.Number => e.GetRawText(),
        _ => null,
    };

    private static string? Limpo(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
