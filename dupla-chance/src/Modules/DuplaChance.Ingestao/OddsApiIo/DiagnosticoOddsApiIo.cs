using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>Liga do odds-api.io que casou com uma competicao do catalogo.</summary>
public sealed record LigaCasadaDiagnostico(string Slug, string? NomeOddsApiIo, string SportKey, string NomeCasa, int? Eventos);

/// <summary>Resolucao de ligas de um esporte: o que casou, o que do catalogo ficou sem par e quantas ligas foram ignoradas.</summary>
public sealed record LigasEsporteDiagnostico(
    string Sport, IReadOnlyList<LigaCasadaDiagnostico> Casadas, IReadOnlyList<string> CatalogoSemPar, int LigasIgnoradas,
    IReadOnlyList<string> AmostraIgnoradas, string? Erro);

/// <summary>
/// Cobertura REAL de um mercado num esporte, na amostra: em quantos eventos cada casa trouxe o mercado com
/// odd valida, e em quantos o Betfair Exchange estava liquido (back+lay, spread dentro do limite).
/// </summary>
public sealed record CoberturaMercadoDiagnostico(
    string Sport, string Mercado, int EventosAmostra, IReadOnlyDictionary<string, int> PrecificadoPorCasa, int BetfairLiquido);

public sealed record DiagnosticoOddsApiIoResposta(
    DateTimeOffset Em, IReadOnlyList<string> Casas, IReadOnlyList<LigasEsporteDiagnostico> Ligas,
    IReadOnlyList<CoberturaMercadoDiagnostico> Cobertura, IReadOnlyList<string> CasasSemPrecoValido, int Requisicoes);

/// <summary>
/// Diagnostico/observabilidade (GET /api/backoffice/oddsapiio/diagnostico, so gestao e so com chave): NAO
/// muda o fluxo de preco.
/// 1) /leagues por esporte -> casa com as 24 competicoes do catalogo + tenis ATP (LigasOddsApiIo, com os
///    overrides de config): lista o que casou (slug usado) e o que ficou SEM par (para preencher
///    Feed__OddsApiIo__Ligas__&lt;slug&gt;=&lt;sport_key&gt;);
/// 2) amostra de eventos pre-jogo das ligas casadas -> /odds/multi (mesmo formato de /odds, 10 por
///    requisicao) com as casas configuradas -> por mercado, quais casas realmente precificaram.
/// Custo: 1 /bookmakers + por esporte 1 /leagues, 1+ /events e ceil(amostra/10) /odds/multi.
/// </summary>
public sealed class DiagnosticoOddsApiIo
{
    // Inclui as chaves da Double Chance servida pela Bet365 (1X/12/X2): sem elas o diagnostico dava falso negativo
    // ("Bet365 nao precifica DC") com a DC presente.
    private static readonly string[] CamposSelecao = ["home", "draw", "away", "over", "under", "yes", "no", "1X", "12", "X2", "none", "odd", "even"];

    private readonly OddsApiIoClient _cliente;
    private readonly OddsApiIoOpcoes _opcoes;
    private readonly TimeProvider _relogio;

    public DiagnosticoOddsApiIo(OddsApiIoClient cliente, IOptions<OddsApiIoOpcoes> opcoes, TimeProvider relogio)
    {
        _cliente = cliente;
        _opcoes = opcoes.Value;
        _relogio = relogio;
    }

    public bool Disponivel => _cliente.TemChave;

    public async Task<DiagnosticoOddsApiIoResposta> ExecutarAsync(int amostraPorEsporte, CancellationToken ct = default)
    {
        var inicio = _cliente.Requisicoes;
        var agora = _relogio.GetUtcNow();
        var amostra = Math.Clamp(amostraPorEsporte, 1, 50);
        var casas = _opcoes.CasasPedidas();
        var ligas = new List<LigasEsporteDiagnostico>();
        var cobertura = new List<CoberturaMercadoDiagnostico>();

        var semPreco = new List<string>();
        try
        {
            foreach (var c in await _cliente.CasasAsync(ct))
                if (c.Name is { } n && casas.Contains(n, StringComparer.OrdinalIgnoreCase)
                    && (c.Active == false || c.Status is "down" or "degraded"))
                    semPreco.Add($"{n} ({c.Status}{(c.Reason is { } r ? $": {r}" : "")})");
        }
        catch (OddsApiIoException ex)
        {
            semPreco.Add($"/bookmakers falhou: {ex.Message}");
        }

        // Todos os esportes com mercados (padrao ou configurados), tenis incluido: e diagnostico.
        var esportes = OddsApiIoOpcoes.MercadosPadrao
            .Concat(_opcoes.MercadosAtivos())
            .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Sport: g.Key, Mercados: g.Last().Value))
            .ToList();

        foreach (var (sport, mercados) in esportes)
        {
            IReadOnlyList<OiLiga> lista;
            try
            {
                lista = await _cliente.LigasAsync(sport, ct);
            }
            catch (OddsApiIoException ex)
            {
                ligas.Add(new LigasEsporteDiagnostico(sport, [], [], 0, [], ex.Message));
                continue;
            }

            var r = LigasOddsApiIo.Resolver(sport, lista, _opcoes.Ligas);
            var porSlug = lista.Where(l => l.Slug is not null).GroupBy(l => l.Slug!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            ligas.Add(new LigasEsporteDiagnostico(sport,
                r.PorSlug.Values.OrderBy(l => l.SportKey)
                    .Select(l => new LigaCasadaDiagnostico(l.SlugOddsApiIo, porSlug.GetValueOrDefault(l.SlugOddsApiIo)?.Name, l.SportKey, l.Nome,
                        porSlug.GetValueOrDefault(l.SlugOddsApiIo)?.EventsCount))
                    .ToList(),
                r.CatalogoSemPar, r.LigasIgnoradas.Count,
                // As ignoradas com mais eventos ajudam a achar o slug certo de quem ficou sem par.
                r.LigasIgnoradas.Select(s => porSlug.GetValueOrDefault(s)).Where(l => l is not null)
                    .OrderByDescending(l => l!.EventsCount ?? 0).Take(30).Select(l => $"{l!.Slug} ({l.Name})").ToList(),
                null));

            if (r.PorSlug.Count == 0) continue;
            IReadOnlyList<OiEvento> eventos;
            try
            {
                eventos = (await _cliente.EventosAsync(sport, agora, agora.AddDays(Math.Max(1, _opcoes.JanelaDias)), ct))
                    .Where(e => e.League?.Slug is { } s && r.PorSlug.ContainsKey(s))
                    // Espalha a amostra pelas ligas (a 1a de cada liga, depois a 2a...).
                    .GroupBy(e => e.League!.Slug!)
                    .SelectMany(g => g.OrderBy(e => e.Date).Select((e, i) => (e, i)))
                    .OrderBy(x => x.i).ThenBy(x => x.e.Date)
                    .Select(x => x.e).Take(amostra).ToList();
            }
            catch (OddsApiIoException)
            {
                continue;
            }

            var nomesMercados = mercados.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var odds = new List<OiEventoOdds>();
            foreach (var lote in eventos.Chunk(OddsApiIoClient.MaxEventosMulti))
            {
                try
                {
                    odds.AddRange((await _cliente.OddsMultiAsync(lote.Select(e => e.Id).ToList(), casas, mercados, ct)).Eventos);
                }
                catch (OddsApiIoException)
                {
                    // Cobertura parcial: segue com o que veio.
                }
            }
            cobertura.AddRange(Cobertura(sport, nomesMercados, casas, odds, _opcoes.Referencia));
        }

        return new DiagnosticoOddsApiIoResposta(agora, casas, ligas, cobertura, semPreco, _cliente.Requisicoes - inicio);
    }

    /// <summary>Por mercado pedido: quantos eventos da amostra cada casa precificou (linha com odd valida) e o Betfair liquido.</summary>
    public static IReadOnlyList<CoberturaMercadoDiagnostico> Cobertura(
        string sport, IReadOnlyList<string> mercados, IReadOnlyList<string> casas, IReadOnlyList<OiEventoOdds> odds, ReferenciaOpcoes referencia)
        => mercados.Select(mercado =>
        {
            var porCasa = casas.ToDictionary(c => c, c => odds.Count(e => Linhas(e, c, mercado).Any(TemOddValida)), StringComparer.OrdinalIgnoreCase);
            var liquido = odds.Count(e => Linhas(e, referencia.CasaExchange, mercado).Any(l => Liquida(l, referencia)));
            return new CoberturaMercadoDiagnostico(sport, mercado, odds.Count, porCasa, liquido);
        }).ToList();

    private static IEnumerable<OiLinha> Linhas(OiEventoOdds e, string casa, string mercado)
    {
        var lista = (e.Bookmakers ?? new()).FirstOrDefault(kv => string.Equals(kv.Key, casa, StringComparison.OrdinalIgnoreCase)).Value;
        return lista?.FirstOrDefault(m => string.Equals(m.Name?.Trim(), mercado, StringComparison.OrdinalIgnoreCase))?.Odds ?? [];
    }

    private static bool TemOddValida(OiLinha l) => CamposSelecao.Any(c => l.Numero(c) is > 1m);

    /// <summary>Liquida: toda selecao presente tem lay, e lay/back - 1 dentro do SpreadMaximoExchange.</summary>
    private static bool Liquida(OiLinha l, ReferenciaOpcoes o)
    {
        var presentes = CamposSelecao.Where(c => l.Numero(c) is > 1m).ToList();
        // Mesmo gate da referencia: volume casado (orderBook.marketMatched) >= LiquidezMinimaExchange.
        if (o.LiquidezMinimaExchange > 0m && (l.Casado() is not { } casado || casado < o.LiquidezMinimaExchange)) return false;
        return presentes.Count >= 2 && presentes.All(c =>
        {
            var back = l.Numero(c)!.Value;
            var lay = l.Numero("lay" + char.ToUpperInvariant(c[0]) + c[1..]);
            return lay is { } x && x >= back && x / back - 1m <= o.SpreadMaximoExchange;
        });
    }
}
