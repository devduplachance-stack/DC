using Microsoft.EntityFrameworkCore;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Orquestrador;

/// <summary>Implementa a porta de leitura dos bilhetes usada pelo fechamento semanal.</summary>
public sealed class BilheteConsulta : IBilheteConsulta, IPerdaClientePort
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

    /// <summary>
    /// RESULTADO DO CLIENTE na janela (inicio, corte]: soma de (retorno - stake) dos bilhetes liquidados.
    /// Positivo = o cliente ganhou (a casa paga no fechamento); e o resultadoSemana. Exatamente o oposto
    /// do ResultadoCasa do mesmo cliente e janela.
    /// </summary>
    public Money ResultadoLiquidado(ClientId cliente, DateTimeOffset inicio, DateTimeOffset corte)
        => new(Liquidados(cliente, inicio, corte).Sum(b => ResultadoFinanceiro.Cliente(b.Valor, b.Retorno)));

    /// <summary>
    /// RESULTADO DA CASA (GGR) na janela (inicio, corte]: soma de (stake - retorno) dos bilhetes liquidados,
    /// de um cliente ou (sem cliente) de todos. Negativo = a casa perdeu (os clientes ganharam).
    /// </summary>
    public Money ResultadoCasa(DateTimeOffset inicio, DateTimeOffset corte, ClientId? cliente = null)
        => new(Liquidados(cliente, inicio, corte).Sum(b => ResultadoFinanceiro.Casa(b.Valor, b.Retorno)));

    /// <summary>Perda liquida (stake - retorno) dos bilhetes criados depois de 'desde' (jogo responsavel).</summary>
    public Money PerdaLiquida(ClientId cliente, DateTimeOffset desde) => new(PerdaLiquida(_db, cliente.Value, desde));

    public static decimal PerdaLiquida(OrquestradorDbContext db, Guid cliente, DateTimeOffset desde)
    {
        desde = desde.ToUniversalTime();
        return db.Bilhetes.AsNoTracking()
            .Where(b => b.ClientId == cliente && b.CriadoEm > desde)
            .Select(b => new { b.Status, b.ValorPago, b.PremioPotencial, b.Valor })
            .AsEnumerable()
            .Sum(b => ResultadoFinanceiro.Casa(b.Valor, ResultadoFinanceiro.Retorno(b.Status, b.ValorPago, b.PremioPotencial)));
    }

    // Soma em memoria: a expressao condicional sobre decimal nao traduz em todo provedor (SQLite).
    private List<(decimal Valor, decimal Retorno)> Liquidados(ClientId? cliente, DateTimeOffset inicio, DateTimeOffset corte)
    {
        inicio = inicio.ToUniversalTime();
        corte = corte.ToUniversalTime();
        var q = _db.Bilhetes.Where(b => b.LiquidadoEm > inicio && b.LiquidadoEm <= corte);
        if (cliente is { } c)
            q = q.Where(b => b.ClientId == c.Value);
        return q.Select(b => new { b.Status, b.ValorPago, b.PremioPotencial, b.Valor })
            .AsEnumerable()
            .Select(b => (b.Valor, ResultadoFinanceiro.Retorno(b.Status, b.ValorPago, b.PremioPotencial)))
            .ToList();
    }
}
