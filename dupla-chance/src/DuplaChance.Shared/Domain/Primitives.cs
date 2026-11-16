namespace DuplaChance.Shared.Domain;

/// <summary>Valor em reais. Uma casa de apostas nao pode errar centavo, entao dinheiro nunca e double.</summary>
public readonly record struct Money(decimal Amount)
{
    public static readonly Money Zero = new(0m);
    public static Money operator +(Money a, Money b) => new(a.Amount + b.Amount);
    public static Money operator -(Money a, Money b) => new(a.Amount - b.Amount);
    public static Money operator *(Money a, decimal f) => new(a.Amount * f);
    public override string ToString() => $"R$ {Amount:0.00}";
}

// Ids fortemente tipados, baseados no id do provedor de odds (string).
public readonly record struct FixtureId(string Value);
public readonly record struct MarketId(string Value);
public readonly record struct SelectionId(string Value);
public readonly record struct ClientId(Guid Value);
public readonly record struct BetId(Guid Value);

public enum FixtureStatus { Scheduled, Live, Suspended, Finished, Postponed, Abandoned }

/// <summary>Estado de um preco. Na duvida, Suspended: o orquestrador recusa aposta sem preco aberto.</summary>
public enum PriceState { Open, Suspended, Closed }

public enum BetType { Simples, Multipla, CriarAposta }

/// <summary>Resultado da apuracao de uma selecao. HalfWon/HalfLost cobrem handicap asiatico de 1/4.</summary>
public enum SettlementResult { Pending, Won, Lost, Void, HalfWon, HalfLost }
