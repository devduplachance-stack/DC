using DuplaChance.Ingestao.TheOddsApi;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao;

/// <summary>
/// Fonte real de odds: The Odds API v4. Para cada sport de TheOddsApi:Sports chama /odds, mapeia e
/// concatena; devolve DOMINIO (LoteOdds) e nao grava nada (o price book guarda, via AtualizadorPrecos).
/// As odds sao referencia; o que a casa aceita continua decidido pelo RiskEvaluator.
///
/// Custo por atualizacao: 1 /odds por sport, cada um custando (mercados x regioes) creditos
/// (padrao h2h,totals x eu = 2). /scores: so preparado no client, nao usado (liquidacao futura).
/// </summary>
public sealed class TheOddsApiFeedSource : IOddsFeedSource
{
    private readonly TheOddsApiClient _cliente;
    private readonly TheOddsApiOpcoes _opcoes;
    private readonly TimeProvider _relogio;
    private readonly ILogger<TheOddsApiFeedSource> _log;

    public TheOddsApiFeedSource(
        TheOddsApiClient cliente, IOptions<TheOddsApiOpcoes> opcoes, TimeProvider relogio, ILogger<TheOddsApiFeedSource> log)
    {
        _cliente = cliente;
        _opcoes = opcoes.Value;
        _relogio = relogio;
        _log = log;
    }

    public string Nome => "the-odds-api";

    public async Task<LoteOdds> BuscarAsync(CancellationToken ct = default)
    {
        if (!_cliente.TemChave)
            throw new FonteIndisponivelException("TheOddsApi:ApiKey nao configurada.");

        // Sport vazio na lista e pulado; lista toda vazia = o sport padrao.
        var sports = _opcoes.SportsAtivos();

        var jogos = new List<Fixture>();
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        var derivados = 0;
        var vistos = new HashSet<FixtureId>();

        foreach (var sport in sports)
        {
            var eventos = await _cliente.OddsAsync(sport, ct);
            if (eventos.Count == 0)
            {
                _log.LogInformation("The Odds API: {Sport} sem eventos; seguindo", sport);
                continue;
            }

            var agora = _relogio.GetUtcNow();
            var (lote, deriv) = TheOddsApiMapeador.MontarLote(eventos, sport, _opcoes.BookmakerKey, agora, _opcoes.LinhasTotais);
            // Mesmo evento em dois sports (nao deveria): o primeiro vence, com tudo o que pende dele.
            var novos = lote.Jogos.Where(j => vistos.Add(j.Id)).ToList();
            var idsJogos = novos.Select(j => j.Id).ToHashSet();
            var idsMercados = lote.Mercados.Where(mk => idsJogos.Contains(mk.FixtureId)).Select(mk => mk.Id).ToHashSet();
            var idsSelecoes = lote.Selecoes.Where(s => idsMercados.Contains(s.MarketId)).Select(s => s.Id).ToHashSet();
            jogos.AddRange(novos);
            mercados.AddRange(lote.Mercados.Where(mk => idsMercados.Contains(mk.Id)));
            selecoes.AddRange(lote.Selecoes.Where(s => idsSelecoes.Contains(s.Id)));
            precos.AddRange(lote.Precos.Where(p => idsSelecoes.Contains(p.SelectionId)));
            derivados += deriv.Count(idsMercados.Contains);

            _log.LogInformation(
                "The Odds API: {Sport}: {Eventos} eventos, {Jogos} com odds da casa {Casa}, {Mercados} mercados ({Derivados} derivados)",
                sport, eventos.Count, lote.Jogos.Count, string.IsNullOrWhiteSpace(_opcoes.BookmakerKey) ? "(1a do evento)" : _opcoes.BookmakerKey,
                lote.Mercados.Count, deriv.Count);
        }

        var c = _cliente.CotaAtual;
        _log.LogInformation(
            "The Odds API: {Sports} sports, {Jogos} jogos, {Mercados} mercados ({Derivados} derivados); cota restante {Restante}, usadas {Usadas}",
            sports.Count, jogos.Count, mercados.Count, derivados, c?.Restante, c?.Usadas);
        return new LoteOdds(jogos, mercados, selecoes, precos);
    }
}
