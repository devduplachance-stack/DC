namespace DuplaChance.Ingestao;

/// <summary>
/// STUB — NAO REGISTRADO. Fonte real de odds de teste (API-Football, plano gratis).
///
/// TODO (quando houver chave da API-Football):
/// - HttpClient com a chave via configuracao (nunca no codigo);
/// - consumir /fixtures, /odds e /odds/live e traduzir para Fixture/Market/Selection/Price;
/// - versionar cada preco (Version sobe a cada mudanca de odd) e preencher AsOf com o instante do feed;
/// - polling adaptativo (mais rapido ao vivo) e cache em Redis;
/// - gravar as sessoes ao vivo para replay (record and replay).
/// Para ativar: registrar esta classe como IOddsFeedSource no IngestaoModule no lugar do FeedSimulado.
/// </summary>
public sealed class ApiFootballFeedSource : IOddsFeedSource
{
    public string Nome => "api-football";

    public Task<LoteOdds> BuscarAsync(CancellationToken ct = default)
        => throw new NotImplementedException("TODO: consumir a API-Football quando a chave existir.");
}
