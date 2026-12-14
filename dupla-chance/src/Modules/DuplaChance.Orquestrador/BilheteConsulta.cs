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

        // Retorno creditado - stake. Ganho: premio (multipla com perna devolvida paga menos que o
        // potencial); Perdido: -stake; Devolvido: 0. Bilhete liquidado antes do ValorPago existir: o
        // Ganho pagava o premio potencial e o Perdido nada.
        // Soma em memoria: poucos bilhetes por cliente na semana, e a expressao condicional sobre decimal
        // nao traduz em todo provedor (SQLite).
        return new Money(liquidados
            .Select(b => new { b.Status, b.ValorPago, b.PremioPotencial, b.Valor })
            .AsEnumerable()
            .Sum(b => (b.ValorPago ?? (b.Status == StatusBilhete.Ganho ? b.PremioPotencial : 0m)) - b.Valor));
    }
}
