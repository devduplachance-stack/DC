namespace DuplaChance.Tests;

/// <summary>Relogio de teste: o teste diz que horas sao.</summary>
internal sealed class RelogioFixo : TimeProvider
{
    public RelogioFixo(DateTimeOffset agora) => Agora = agora;

    public DateTimeOffset Agora { get; set; }

    public override DateTimeOffset GetUtcNow() => Agora.ToUniversalTime();
}
