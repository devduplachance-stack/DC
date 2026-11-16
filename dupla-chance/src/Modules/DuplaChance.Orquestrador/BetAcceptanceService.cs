using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Orquestrador;

/// <summary>
/// Motor de aceitacao. Coordena odds -> risco -> carteira -> registro do bilhete.
/// Regra de ouro: na duvida, recusa (sem preco aberto vigente, nao aceita).
/// Semana 3: executar os passos 3-5 numa UNICA transacao local do Postgres (tudo ou nada).
/// </summary>
public sealed class BetAcceptanceService : IBetAcceptanceService
{
    private readonly IOddsIngestionPort _odds;
    private readonly IRiskEvaluator _risco;
    private readonly IWalletService _carteira;

    public BetAcceptanceService(IOddsIngestionPort odds, IRiskEvaluator risco, IWalletService carteira)
    {
        _odds = odds;
        _risco = risco;
        _carteira = carteira;
    }

    public PlacementResult Apostar(BetSlipInput aposta)
    {
        // 1) odd vigente + mercado aberto (na duvida, recusa)
        // 2) risco -> aceitar / recusar / descarregar
        // 3) reservar credito (idempotente)
        // 4) registrar bilhete
        // 5) se algo falhar, a transacao desfaz tudo
        throw new NotImplementedException("Semana 3: implementar o fluxo de aceitacao como transacao local.");
    }
}
