namespace DuplaChance.Shared.Domain;

/// <summary>Uma selecao escolhida pelo cliente, com a odd que ele viu (para validar no aceite).</summary>
public sealed record BetSelectionInput(
    FixtureId FixtureId,
    MarketId MarketId,
    SelectionId SelectionId,
    decimal OddVista,
    long VersionVista,
    string? BlocoSameGame = null,   // aditivo: chave do bloco same-game (Criar aposta) a que a selecao pertence; null = perna simples
    decimal? OddBlocoVista = null); // aditivo: odd combinada do bloco que o cliente viu (igual em todas as selecoes do bloco)

/// <summary>
/// Pedido de aposta. RequestId e o identificador da requisicao (idempotencia): a mesma requisicao
/// do mesmo cliente, repetida, devolve o mesmo bilhete e nao reserva credito de novo.
/// </summary>
public sealed record BetSlipInput(
    ClientId Cliente,
    BetType Tipo,
    IReadOnlyList<BetSelectionInput> Selecoes,
    Money Valor,
    string RequestId,
    decimal? OddCombinadaVista = null, // aditivo: Criar Aposta (odd combinada que o cliente viu)
    string? Turbinada = null);         // aditivo: id da oferta "Odds Turbinadas" (a casa honra a odd turbinada se a oferta segue vigente)

public enum PlacementStatus { Aceita, Recusada, EnviadaParaDescarrego }

public sealed record PlacementResult(
    PlacementStatus Status,
    BetId? BetId,
    decimal? OddTotal,
    Money? RetornoPossivel,
    string? Motivo);
