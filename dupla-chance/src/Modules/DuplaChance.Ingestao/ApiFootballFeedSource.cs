using DuplaChance.Ingestao.ApiFootball;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao;

/// <summary>A fonte real nao pode buscar agora (sem chave, cota baixa). Quem chama cai no fallback.</summary>
public sealed class FonteIndisponivelException : Exception
{
    public FonteIndisponivelException(string mensagem) : base(mensagem) { }
}

/// <summary>Placar final de um jogo encerrado (fixture.goals com status FT/AET/PEN), para a liquidacao.</summary>
public sealed record PlacarFinal(FixtureId Jogo, int GolsMandante, int GolsVisitante, DateTimeOffset VistoEm);

/// <summary>
/// Fonte real de odds: API-Football v3 (plano gratis, 100 req/dia). Chama o ApiFootballClient e
/// devolve DOMINIO (LoteOdds); nao grava nada: o price book e quem guarda (AtualizadorPrecos).
/// As odds sao referencia; o que a casa aceita continua decidido pelo RiskEvaluator.
///
/// Custo por atualizacao: /status (nao conta) + /fixtures (1) + /odds (1 por pagina de 10 jogos,
/// filtrado por liga+temporada+casa, ate MaxPaginasOdds) + /fixtures?ids (1 a cada 20 jogos que ja
/// sairam do "next", so quando houver). /odds/bets e /odds/bookmakers: 1 vez por processo.
/// Ao vivo (/odds/live): so preparado no client, nao usado (ids de aposta diferentes do pre-jogo).
/// </summary>
public sealed class ApiFootballFeedSource : IOddsFeedSource
{
    /// <summary>Ordem de preferencia quando ApiFootball:BookmakerId nao esta configurado.</summary>
    public static readonly string[] CasasPreferidas = ["Bet365", "Pinnacle", "Bwin", "1xBet", "Betfair", "William Hill"];

    private readonly ApiFootballClient _cliente;
    private readonly ApiFootballOpcoes _opcoes;
    private readonly TimeProvider _relogio;
    private readonly ILogger<ApiFootballFeedSource> _log;

    private IdsApostas? _ids;
    private int? _casa;
    // Jogos ja entregues ao book e ainda nao encerrados: quando saem do "next" (comecaram), a fonte
    // busca o estado deles por id para o book fechar os mercados e para guardar o placar final.
    private readonly HashSet<long> _emAberto = new();
    private readonly Dictionary<FixtureId, PlacarFinal> _placares = new();
    private readonly object _trava = new();

    public ApiFootballFeedSource(
        ApiFootballClient cliente, IOptions<ApiFootballOpcoes> opcoes, TimeProvider relogio, ILogger<ApiFootballFeedSource> log)
    {
        _cliente = cliente;
        _opcoes = opcoes.Value;
        _relogio = relogio;
        _log = log;
    }

    public string Nome => "api-football";

    /// <summary>Placares finais vistos ate agora (ainda nao ligados a liquidacao automatica).</summary>
    public IReadOnlyCollection<PlacarFinal> PlacaresFinais
    {
        get { lock (_trava) return _placares.Values.ToList(); }
    }

    public async Task<LoteOdds> BuscarAsync(CancellationToken ct = default)
    {
        if (!_cliente.TemChave)
            throw new FonteIndisponivelException("ApiFootball:ApiKey nao configurada.");

        // /status nao conta na cota: confere antes de gastar.
        var cota = await _cliente.ObterStatusAsync(ct);
        if (CotaBaixa(cota))
            throw new FonteIndisponivelException(
                $"cota diaria baixa ({cota.RestanteDia} restantes, minimo {_opcoes.CotaMinimaDiaria}).");

        var ids = await IdsApostasAsync(ct);
        var casa = await CasaAsync(ct);

        var proximos = await _cliente.ProximosJogosAsync(_opcoes.LigaId, _opcoes.Season, _opcoes.ProximosJogos, ct);
        var odds = await OddsAsync(casa, ct);
        var atualizados = await AtualizarSaidosAsync(proximos, ct);

        var agora = _relogio.GetUtcNow();
        var lote = ApiFootballMapeador.MontarLote(proximos, odds, atualizados, casa, ids, agora);
        Registrar(lote, atualizados, agora);

        var c = _cliente.CotaAtual;
        _log.LogInformation(
            "API-Football: liga {Liga}/{Season}, casa {Casa}: {Proximos} proximos jogos, {ComOdds} com odds, {Mercados} mercados, {Atualizados} atualizados por id; cota restante {RestanteDia}/{LimiteDia} no dia",
            _opcoes.LigaId, _opcoes.Season, casa, proximos.Count, lote.Jogos.Count - atualizados.Count, lote.Mercados.Count,
            atualizados.Count, c?.RestanteDia, c?.LimiteDia);
        return lote;
    }

    private bool CotaBaixa(CotaApiFootball? cota) => cota?.RestanteDia is { } r && r < _opcoes.CotaMinimaDiaria;

    private async Task<IdsApostas> IdsApostasAsync(CancellationToken ct)
    {
        if (_ids is not null) return _ids;
        try
        {
            _ids = IdsApostas.DoCatalogo(await _cliente.TiposDeApostaAsync(ct));
            if (_ids != IdsApostas.Padrao)
                _log.LogWarning("API-Football: ids de aposta diferentes do padrao: {Ids}", _ids);
        }
        catch (ApiFootballException ex)
        {
            // Sem o catalogo, os ids padrao + o casamento por nome bastam; tenta de novo na proxima.
            _log.LogWarning(ex, "API-Football: /odds/bets falhou; usando os ids padrao nesta atualizacao");
            return IdsApostas.Padrao;
        }
        return _ids;
    }

    private async Task<int> CasaAsync(CancellationToken ct)
    {
        if (_opcoes.BookmakerId is { } configurada) return configurada;
        if (_casa is { } escolhida) return escolhida;

        var casas = await _cliente.CasasAsync(ct);
        var preferida = CasasPreferidas
            .Select(n => casas.FirstOrDefault(c => string.Equals(c.Name?.Trim(), n, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(c => c is not null)
            ?? casas.OrderBy(c => c.Id).FirstOrDefault()
            ?? throw new FonteIndisponivelException("/odds/bookmakers nao devolveu nenhuma casa.");

        _casa = preferida.Id;
        _log.LogInformation("API-Football: ApiFootball:BookmakerId vazio; usando {Casa} (id {Id}) como referencia",
            preferida.Name, preferida.Id);
        return preferida.Id;
    }

    private async Task<List<AfOddsItem>> OddsAsync(int casa, CancellationToken ct)
    {
        var todas = new List<AfOddsItem>();
        for (var pagina = 1; pagina <= Math.Max(1, _opcoes.MaxPaginasOdds); pagina++)
        {
            var (itens, paging) = await _cliente.OddsAsync(_opcoes.LigaId, _opcoes.Season, casa, pagina, ct);
            todas.AddRange(itens);

            if (paging is null || paging.Current >= paging.Total) break;
            var cota = _cliente.CotaAtual;
            if (cota?.RestanteMinuto is 0 || CotaBaixa(cota))
            {
                _log.LogWarning("API-Football: parando /odds na pagina {Pagina} de {Total} para poupar a cota ({Minuto}/min, {Dia}/dia restantes)",
                    pagina, paging.Total, cota?.RestanteMinuto, cota?.RestanteDia);
                break;
            }
            if (pagina == _opcoes.MaxPaginasOdds && paging.Total > pagina)
                _log.LogWarning("API-Football: /odds tem {Total} paginas; lidas {Max} (ApiFootball:MaxPaginasOdds)", paging.Total, pagina);
        }
        return todas;
    }

    /// <summary>Jogos entregues antes que nao vieram no "next" (ja comecaram/acabaram): estado por id.</summary>
    private async Task<List<AfFixtureItem>> AtualizarSaidosAsync(IReadOnlyList<AfFixtureItem> proximos, CancellationToken ct)
    {
        List<long> saidos;
        lock (_trava)
        {
            var noNext = proximos.Select(p => p.Fixture.Id).ToHashSet();
            saidos = _emAberto.Where(id => !noNext.Contains(id)).Order().ToList();
        }

        var atualizados = new List<AfFixtureItem>();
        foreach (var bloco in saidos.Chunk(20))
            atualizados.AddRange(await _cliente.JogosPorIdAsync(bloco, ct));
        return atualizados;
    }

    private void Registrar(LoteOdds lote, IReadOnlyList<AfFixtureItem> atualizados, DateTimeOffset agora)
    {
        lock (_trava)
        {
            foreach (var j in lote.Jogos)
            {
                if (ApiFootballMapeador.IdApiFootball(j.Id) is not { } id) continue;
                if (j.Status is FixtureStatus.Scheduled or FixtureStatus.Live or FixtureStatus.Suspended)
                    _emAberto.Add(id);
                else
                    _emAberto.Remove(id); // encerrado, adiado ou cancelado: o book ja fechou os mercados
            }

            foreach (var a in atualizados)
            {
                if (ApiFootballMapeador.MapearStatus(a.Fixture.Status?.Short) == FixtureStatus.Finished
                    && a.Goals is { Home: { } casa, Away: { } fora })
                {
                    var jogo = ApiFootballMapeador.IdJogo(a.Fixture.Id);
                    _placares[jogo] = new PlacarFinal(jogo, casa, fora, agora);
                }
            }
        }
    }
}
