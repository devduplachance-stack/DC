namespace DuplaChance.Shared.Domain;

public sealed record Sport(string Id, string Nome);

public sealed record Competition(string Id, string Nome, string SportId, bool Ativa);

public sealed record Fixture(
    FixtureId Id,
    string CompetitionId,
    string Mandante,
    string Visitante,
    DateTimeOffset Inicio,
    FixtureStatus Status);

public sealed record Market(
    MarketId Id,
    FixtureId FixtureId,
    string Tipo,           // ex.: "1x2", "total_gols", "handicap_asiatico"
    string Nome,
    PriceState Estado);

public sealed record Selection(
    SelectionId Id,
    MarketId MarketId,
    string Rotulo);        // ex.: "Mandante", "Mais de 2.5"

/// <summary>Preco versionado. Version + AsOf permitem recusar aposta em odd vencida.</summary>
public sealed record Price(
    SelectionId SelectionId,
    decimal Odd,
    PriceState Estado,
    long Version,
    DateTimeOffset AsOf);
