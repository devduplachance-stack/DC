namespace DuplaChance.Carteira;

/// <summary>
/// Marca de que o fechamento de um corte ja rodou para um cliente. So de acrescimo (append-only),
/// gravada SEMPRE que um fechamento executa, mesmo quando a zeragem e 0 e nao ha nada a pagar.
/// Serve de idempotencia (indice unico em cliente + corte) e de auditoria do que foi apurado.
/// </summary>
public sealed class FechamentoSemana
{
    private FechamentoSemana() { } // EF

    public FechamentoSemana(Guid clientId, DateTimeOffset corte, decimal resultado, decimal aPagar, decimal somaAbertos)
    {
        ClientId = clientId;
        Corte = corte;
        Resultado = resultado;
        APagar = aPagar;
        SomaAbertos = somaAbertos;
    }

    public long Id { get; private set; }
    public Guid ClientId { get; private set; }
    public DateTimeOffset Corte { get; private set; }
    public decimal Resultado { get; private set; }     // negativo = cliente ficou devendo
    public decimal APagar { get; private set; }        // o que a casa paga por Pix
    public decimal SomaAbertos { get; private set; }   // stakes dos bilhetes abertos no corte
}
