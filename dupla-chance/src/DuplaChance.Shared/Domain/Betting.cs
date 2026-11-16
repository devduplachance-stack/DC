namespace DuplaChance.Shared.Domain;

/// <summary>Uma selecao escolhida pelo cliente, com a odd que ele viu (para validar no aceite).</summary>
public sealed record BetSelectionInput(
    FixtureId FixtureId,
    MarketId MarketId,
    SelectionId SelectionId,
    decimal OddVista,
    long VersionVista);

public sealed record BetSlipInput(
    ClientId Cliente,
    BetType Tipo,
    IReadOnlyList<BetSelectionInput> Selecoes,
    Money Valor);

public enum PlacementStatus { Aceita, Recusada, EnviadaParaDescarrego }

public sealed record PlacementResult(
    PlacementStatus Status,
    BetId? BetId,
    decimal? OddTotal,
    Money? RetornoPossivel,
    string? Motivo);
