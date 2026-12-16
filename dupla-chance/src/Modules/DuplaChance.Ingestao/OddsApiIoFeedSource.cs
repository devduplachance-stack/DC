using DuplaChance.Ingestao.OddsApiIo;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao;

/// <summary>
/// Fonte real de odds: odds-api.io v3 (Feed:Fonte=oddsapiio). DORMENTE sem Feed:OddsApiIo:ApiKey: nem chama a
/// API e o fallback cai no simulado, como as outras fontes. So pre-jogo, so REST (sem WebSocket, nada ao vivo).
///
/// Rodada (job periodico, Feed:OddsApiIo:IntervaloPreJogo):
/// 1. GET /bookmakers (sem chave): casas down (e degraded, salvo AceitarCasaDegradada) nao ancoram preco;
/// 2. por esporte de Feed:OddsApiIo:Mercados (tenis so com Feed:Tenis:Habilitado): GET /leagues (cache de
///    CacheLigasHoras) -> mapa para o catalogo (LigasOddsApiIo; sem par = log e pula);
/// 3. GET /events?status=pending na janela (paginado), so as ligas mapeadas;
/// 4. GET /odds/multi de 10 em 10 eventos (1 requisicao cada), parando se x-ratelimit-remaining cair abaixo
///    de ReservaRequisicoes;
/// 5. OddsApiIoMapeador: referencia sem vig pela hierarquia + margem -> LoteOdds. Loga a fonte de cada mercado.
/// Devolve DOMINIO e nao grava nada (o price book guarda, via AtualizadorPrecos; o fator global entra na oferta).
/// </summary>
public sealed class OddsApiIoFeedSource : IOddsFeedSource
{
    /// <summary>Categoria do log por mercado (Debug): "qual fonte ancorou cada mercado".</summary>
    public const string LogAncoras = "DuplaChance.Ingestao.OddsApiIo.Ancoras";

    private readonly OddsApiIoClient _cliente;
    private readonly OddsApiIoOpcoes _opcoes;
    private readonly FeedTenisOpcoes _tenis;
    private readonly TimeProvider _relogio;
    private readonly ILogger<OddsApiIoFeedSource> _log;
    private readonly ILogger _logAncoras;
    private readonly IPrecificador _precificador;
    private readonly CoberturaModeloOddsApiIo? _cobertura;
    private readonly Dictionary<string, (ResolucaoLigas Ligas, DateTimeOffset Em)> _cacheLigas = new(StringComparer.OrdinalIgnoreCase);

    public OddsApiIoFeedSource(
        OddsApiIoClient cliente, IOptions<OddsApiIoOpcoes> opcoes, TimeProvider relogio, ILoggerFactory logs,
        IPrecificador precificador, IOptions<FeedTenisOpcoes>? tenis = null, CoberturaModeloOddsApiIo? cobertura = null)
    {
        _precificador = precificador;
        _cliente = cliente;
        _opcoes = opcoes.Value;
        _tenis = tenis?.Value ?? new FeedTenisOpcoes();
        _relogio = relogio;
        _log = logs.CreateLogger<OddsApiIoFeedSource>();
        _logAncoras = logs.CreateLogger(LogAncoras);
        _cobertura = cobertura;
    }

    public string Nome => "odds-api-io";

    /// <summary>Cada /odds/multi devolve o book atual inteiro do evento: o que nao veio parou de ser cotado.</summary>
    public bool LoteCompletoPorJogo => true;

    /// <summary>Esportes da rodada: as chaves de Mercados; tenis so com Feed:Tenis:Habilitado.</summary>
    public IReadOnlyList<(string Sport, string Mercados)> EsportesDaRodada()
        => _opcoes.MercadosAtivos()
            .Where(kv => _tenis.Habilitado || !string.Equals(kv.Key, SportsOddsApiIo.Tenis, StringComparison.OrdinalIgnoreCase))
            .Select(kv => (kv.Key, kv.Value))
            .ToList();

    public async Task<LoteOdds> BuscarAsync(CancellationToken ct = default)
    {
        if (!_cliente.TemChave)
            throw new FonteIndisponivelException("Feed:OddsApiIo:ApiKey nao configurada.");

        IReadOnlyList<NivelReferencia> niveis;
        try
        {
            niveis = _opcoes.Referencia.Niveis();
        }
        catch (InvalidOperationException ex)
        {
            throw new FonteIndisponivelException(ex.Message);
        }

        var casas = _opcoes.CasasPedidas();
        if (casas.Count == 0)
            throw new FonteIndisponivelException("Feed:OddsApiIo:Bookmakers vazio.");

        var inicioRequisicoes = _cliente.Requisicoes;
        var agora = _relogio.GetUtcNow();
        var invalidas = await CasasInvalidasAsync(ct);
        var ctx = new ContextoMapeamento(agora, _opcoes, niveis, invalidas, _precificador);

        var jogos = new List<Fixture>();
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        var ancoras = new List<AncoraMercado>();
        var statusModelo = new List<StatusModeloJogo>();
        var orcamentoEsgotado = false;
        var esportes = EsportesDaRodada();
        var semLigas = 0;

        foreach (var (sport, mercadosSport) in esportes)
        {
            if (orcamentoEsgotado) break;
            var ligas = await LigasAsync(sport, ct);
            if (ligas is null)
            {
                semLigas++;
                continue;
            }
            if (ligas.PorSlug.Count == 0)
            {
                _log.LogWarning("odds-api.io: {Sport} sem nenhuma liga do catalogo mapeada; pulando", sport);
                continue;
            }

            var eventos = (await _cliente.EventosAsync(sport, agora, agora.AddDays(Math.Max(1, _opcoes.JanelaDias)), ct))
                .Where(e => e.League?.Slug is { } s && ligas.PorSlug.ContainsKey(s) && e.Date > agora)
                .ToList();
            if (eventos.Count == 0)
            {
                _log.LogInformation("odds-api.io: {Sport} sem eventos pre-jogo nas ligas mapeadas; seguindo", sport);
                continue;
            }

            var comOdds = new List<(OiEventoOdds, LigaResolvida)>();
            var ausentes = 0;
            foreach (var lote in eventos.Chunk(OddsApiIoClient.MaxEventosMulti))
            {
                if (_cliente.CotaAtual?.Restante is { } restante && restante < _opcoes.ReservaRequisicoes)
                {
                    _log.LogWarning(
                        "odds-api.io: x-ratelimit-remaining {Restante} abaixo da reserva {Reserva}; o resto da rodada fica para o proximo ciclo",
                        restante, _opcoes.ReservaRequisicoes);
                    orcamentoEsgotado = true;
                    break;
                }
                var r = await _cliente.OddsMultiAsync(lote.Select(e => e.Id).ToList(), casas, mercadosSport, ct);
                ausentes += r.Ausentes.Count;
                foreach (var eo in r.Eventos)
                    if (eo.League?.Slug is { } s && ligas.PorSlug.TryGetValue(s, out var liga))
                        comOdds.Add((eo, liga));
            }

            var mapeado = OddsApiIoMapeador.MontarLote(comOdds, ctx);
            var novos = mapeado.Lote.Jogos.Where(j => !jogos.Any(x => x.Id == j.Id)).ToList();
            var idsJogos = novos.Select(j => j.Id).ToHashSet();
            var idsMercados = mapeado.Lote.Mercados.Where(mk => idsJogos.Contains(mk.FixtureId)).Select(mk => mk.Id).ToHashSet();
            var idsSelecoes = mapeado.Lote.Selecoes.Where(s => idsMercados.Contains(s.MarketId)).Select(s => s.Id).ToHashSet();
            jogos.AddRange(novos);
            mercados.AddRange(mapeado.Lote.Mercados.Where(mk => idsMercados.Contains(mk.Id)));
            selecoes.AddRange(mapeado.Lote.Selecoes.Where(s => idsSelecoes.Contains(s.Id)));
            precos.AddRange(mapeado.Lote.Precos.Where(p => idsSelecoes.Contains(p.SelectionId)));
            ancoras.AddRange(mapeado.Ancoras.Where(a => idsMercados.Contains(a.Mercado)));
            statusModelo.AddRange((mapeado.Modelo ?? []).Where(x => idsJogos.Contains(x.Jogo)));

            _log.LogInformation(
                "odds-api.io: {Sport}: {Eventos} eventos nas ligas mapeadas, {ComOdds} com odds, {Ausentes} ausentes (X-Missing-Event-Ids), {Jogos} jogos, {Mercados} mercados",
                sport, eventos.Count, comOdds.Count, ausentes, novos.Count, idsMercados.Count);
        }

        // Nenhum esporte conseguiu o /leagues (API fora): falha a rodada, para o fallback/ultimo lote valerem
        // em vez de um lote vazio.
        if (esportes.Count > 0 && semLigas == esportes.Count)
            throw new FonteIndisponivelException("odds-api.io: /leagues falhou em todos os esportes.");

        foreach (var a in ancoras)
            _logAncoras.LogDebug("odds-api.io: mercado {Mercado} ancorado por {Fonte}, tier {Tier}, margem {Margem:0.###}",
                a.Mercado.Value, a.Fonte, a.Tier, a.Margem);
        var porNivel = ancoras.GroupBy(a => a.Nivel).OrderBy(g => g.Key)
            .Select(g => $"{ReferenciaSemVig.Rotulo(g.Key)}={g.Count()}");
        _log.LogInformation("odds-api.io: ancoras da referencia sem vig: {PorNivel} (hierarquia {Hierarquia})",
            string.Join(", ", porNivel), string.Join(" > ", niveis.Select(x => x.ToString().ToLowerInvariant())));

        // Modelo de gols por evento: calibrou (N mercados) ou por que nao (sem 1x2 justo / sem linha .5).
        foreach (var x in statusModelo)
            if (x.Calibrou)
                _log.LogInformation("odds-api.io: modelo {Jogo} ({Mandante} x {Visitante}) calibrou: {Mercados} mercados (tier {Tier})",
                    x.Jogo.Value, x.Mandante, x.Visitante, x.Mercados, x.Tier);
            else
                _log.LogInformation("odds-api.io: modelo {Jogo} ({Mandante} x {Visitante}) nao calibrou: {Motivo}",
                    x.Jogo.Value, x.Mandante, x.Visitante, x.Motivo);
        if (statusModelo.Count > 0)
        {
            var c = _cobertura?.Registrar(statusModelo, agora) ?? new CoberturaModeloOddsApiIo().Registrar(statusModelo, agora);
            _log.LogInformation("odds-api.io: modelo de gols em {ComModelo}/{Jogos} jogos de futebol pre-jogo ({SemUmXDois} sem 1x2 justo, {SemLinha} sem linha .5)",
                c.ComModelo, c.JogosFutebolPreJogo, c.SemUmXDois, c.SemLinhaMeia);
        }

        LogarOrcamento(_cliente.Requisicoes - inicioRequisicoes);
        return new LoteOdds(jogos, mercados, selecoes, precos);
    }

    /// <summary>Estimativa de requisicoes/hora com o intervalo atual vs o plano. Acima: aviso.</summary>
    private void LogarOrcamento(int requisicoesRodada)
    {
        var intervalo = _opcoes.IntervaloPreJogo < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : _opcoes.IntervaloPreJogo;
        var porHora = (int)Math.Ceiling(requisicoesRodada * (TimeSpan.FromHours(1) / intervalo));
        var c = _cliente.CotaAtual;
        if (porHora > _opcoes.OrcamentoRequisicoesHora)
            _log.LogWarning(
                "odds-api.io: {Rodada} requisicoes nesta rodada a cada {Intervalo} = ~{PorHora}/h, acima do orcamento {Orcamento}/h; aumente Feed:OddsApiIo:IntervaloPreJogo",
                requisicoesRodada, intervalo, porHora, _opcoes.OrcamentoRequisicoesHora);
        else
            _log.LogInformation("odds-api.io: {Rodada} requisicoes nesta rodada (~{PorHora}/h de {Orcamento}); restante {Restante}/{Limite}, reset {Reset}",
                requisicoesRodada, porHora, _opcoes.OrcamentoRequisicoesHora, c?.Restante, c?.Limite, c?.Reset);
    }

    /// <summary>
    /// Casas que nao ancoram preco: down sempre; degraded salvo AceitarCasaDegradada; inativas. Falha no
    /// /bookmakers: segue sem o filtro (a API ja tira as down e a idade da odd continua conferida).
    /// </summary>
    private async Task<IReadOnlySet<string>> CasasInvalidasAsync(CancellationToken ct)
    {
        var invalidas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var c in await _cliente.CasasAsync(ct))
            {
                if (string.IsNullOrWhiteSpace(c.Name)) continue;
                var status = c.Status?.Trim().ToLowerInvariant();
                if (c.Active == false || status == "down" || (status == "degraded" && !_opcoes.AceitarCasaDegradada))
                    invalidas.Add(c.Name.Trim());
            }
            var pedidas = _opcoes.CasasPedidas().Where(invalidas.Contains).ToList();
            if (pedidas.Count > 0)
                _log.LogWarning("odds-api.io: casas sem preco valido nesta rodada (down/degraded/inativa): {Casas}", string.Join(", ", pedidas));
        }
        catch (OddsApiIoException ex)
        {
            _log.LogWarning("odds-api.io: /bookmakers falhou ({Erro}); seguindo sem o filtro de status", ex.Message);
        }
        return invalidas;
    }

    private async Task<ResolucaoLigas?> LigasAsync(string sport, CancellationToken ct)
    {
        var agora = _relogio.GetUtcNow();
        if (_cacheLigas.TryGetValue(sport, out var c) && agora - c.Em < TimeSpan.FromHours(Math.Max(1, _opcoes.CacheLigasHoras)))
            return c.Ligas;
        try
        {
            var r = LigasOddsApiIo.Resolver(sport, await _cliente.LigasAsync(sport, ct), _opcoes.Ligas);
            _cacheLigas[sport] = (r, agora);
            _log.LogInformation("odds-api.io: {Sport}: ligas mapeadas: {Mapeadas}",
                sport, string.Join(", ", r.PorSlug.Values.Select(l => $"{l.SlugOddsApiIo}->{l.SportKey}")));
            if (r.CatalogoSemPar.Count > 0)
                _log.LogWarning("odds-api.io: {Sport}: competicoes do catalogo sem liga no /leagues (puladas; ajuste Feed:OddsApiIo:Ligas): {SemPar}",
                    sport, string.Join(", ", r.CatalogoSemPar));
            return r;
        }
        catch (OddsApiIoException ex)
        {
            _log.LogWarning("odds-api.io: /leagues de {Sport} falhou ({Erro}); {Acao}", sport, ex.Message,
                c.Ligas is null ? "pulando o esporte" : "usando o mapa anterior");
            return c.Ligas;
        }
    }
}
