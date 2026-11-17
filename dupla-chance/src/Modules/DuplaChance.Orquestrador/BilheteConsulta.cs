using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Orquestrador;

/// <summary>Implementa a porta de leitura dos bilhetes usada pelo fechamento semanal.</summary>
public sealed class BilheteConsulta : IBilheteConsulta
{
    private readonly OrquestradorDbContext _db;
    public BilheteConsulta(OrquestradorDbContext db) => _db = db;

    public Money SomaStakesAbertos(ClientId cliente, DateTimeOffset corte)
    {
        var id = cliente.Value;
        corte = corte.ToUniversalTime();

        // Aberto NO CORTE: ja existia no corte e ainda nao tinha sido liquidado ate ele
        // (segue Aberto, ou foi liquidado depois do corte).
        return new Money(_db.Bilhetes
            .Where(b => b.ClientId == id && b.CriadoEm <= corte
                        && (b.Status == StatusBilhete.Aberto || b.LiquidadoEm > corte))
            .Sum(b => b.Valor));
    }

    public Money ResultadoLiquidado(ClientId cliente, DateTimeOffset inicio, DateTimeOffset corte)
    {
        var id = cliente.Value;
        inicio = inicio.ToUniversalTime();
        corte = corte.ToUniversalTime();

        var liquidados = _db.Bilhetes
            .Where(b => b.ClientId == id && b.LiquidadoEm > inicio && b.LiquidadoEm <= corte);

        // Ganho: premio - stake (o premio gravado no aceite e stake x odd total). Perdido: -stake.
        var ganhos = liquidados.Where(b => b.Status == StatusBilhete.Ganho).Sum(b => b.PremioPotencial - b.Valor);
        var perdas = liquidados.Where(b => b.Status == StatusBilhete.Perdido).Sum(b => b.Valor);
        return new Money(ganhos - perdas);
    }
}
