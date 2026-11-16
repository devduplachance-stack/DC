using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>
/// Adaptador da fonte de odds de TESTE (API-Football). Traduz o feed para o modelo canonico
/// e expoe o estado atual via IOddsIngestionPort. Trocar de fonte = trocar este adaptador.
///
/// Semana 3: implementar o Worker que consome /odds e /odds/live, versiona cada preco,
/// grava no Redis e grava as sessoes ao vivo para replay (record and replay).
/// </summary>
public sealed class ApiFootballAdapter : IOddsIngestionPort
{
    // TODO Semana 3: cache de precos em Redis + atualizacao por polling adaptativo.
    public Price? ObterPrecoAtual(SelectionId selecao)
        => throw new NotImplementedException("Semana 3: ler o preco vigente do cache de ingestao.");

    public bool MercadoAberto(MarketId mercado)
        => throw new NotImplementedException("Semana 3: checar estado do mercado (Open/Suspended/Closed).");
}
