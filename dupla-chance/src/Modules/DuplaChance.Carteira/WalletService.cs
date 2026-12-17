using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Carteira;

/// <summary>
/// Carteira sobre o livro-caixa. O saldo nunca e um campo: e sempre a soma dos lancamentos.
/// Toda escrita e idempotente pela IdempotencyKey (indice unico no banco).
/// </summary>
public sealed class WalletService : IWalletService
{
    private readonly CarteiraDbContext _db;
    private readonly TimeProvider _relogio;

    /// <param name="relogio">Carimba o CriadoEm de cada lancamento. Sem ele, o relogio do sistema.</param>
    public WalletService(CarteiraDbContext db, TimeProvider? relogio = null)
    {
        _db = db;
        _relogio = relogio ?? TimeProvider.System;
    }

    public Money SaldoDisponivel(ClientId cliente)
        => new(_db.Lancamentos.Where(x => x.ClientId == cliente.Value).Sum(x => x.Valor));

    public bool TemCredito(ClientId cliente, Money valor)
        => SaldoDisponivel(cliente).Amount >= valor.Amount;

    /// <summary>
    /// O gerente libera credito: lancamento CreditoLiberado de +valor. Devolve true se lancou agora;
    /// false se a chave ja existia (mesma liberacao reenviada: nada mudou).
    /// </summary>
    public bool LiberarCredito(ClientId cliente, Money valor, string idempotencyKey)
        => Lancar(cliente, LedgerType.CreditoLiberado, +Positivo(valor), idempotencyKey);

    /// <summary>Aposta aceita: lancamento Aposta de -valor (o saldo cai na hora).</summary>
    public void ReservarAposta(ClientId cliente, Money valor, string idempotencyKey)
        => Lancar(cliente, LedgerType.Aposta, -Positivo(valor), idempotencyKey);

    /// <summary>
    /// Aposta ganha liquidada: lancamento Premio de +valor (valor apostado x odd total), carimbado
    /// com o instante da liquidacao (e nao com o relogio), para cair na mesma semana do bilhete.
    /// </summary>
    public void CreditarPremio(ClientId cliente, Money valor, string idempotencyKey, DateTimeOffset liquidadoEm)
        => Lancar(cliente, LedgerType.Premio, +Positivo(valor), idempotencyKey, liquidadoEm);

    /// <summary>Aposta devolvida (anulada, push): o stake volta, no extrato como "Aposta devolvida".</summary>
    public void CreditarDevolucao(ClientId cliente, Money valor, string idempotencyKey, DateTimeOffset liquidadoEm)
        => Lancar(cliente, LedgerType.ApostaDevolvida, +Positivo(valor), idempotencyKey, liquidadoEm);

    public void CreditarLiquidacao(ClientId cliente, Money valor, string idempotencyKey, DateTimeOffset liquidadoEm)
        => Lancar(cliente, LedgerType.Liquidacao, +Positivo(valor), idempotencyKey, liquidadoEm);

    public void CreditarCashout(ClientId cliente, Money valor, string idempotencyKey, DateTimeOffset em)
        => Lancar(cliente, LedgerType.Cashout, +Positivo(valor), idempotencyKey, em);

    private static decimal Positivo(Money valor)
        => valor.Amount > 0m
            ? valor.Amount
            : throw new ArgumentOutOfRangeException(nameof(valor), "O valor deve ser positivo.");

    /// <summary>
    /// Insere o lancamento uma unica vez por chave. Chave repetida = mesma mensagem reprocessada:
    /// nao insere de novo e nao e erro. Devolve true so quando este chamado inseriu.
    /// </summary>
    private bool Lancar(
        ClientId cliente, LedgerType tipo, decimal valorComSinal, string idempotencyKey, DateTimeOffset? criadoEm = null)
    {
        var lancamento = new LedgerEntry(
            cliente.Value, tipo, valorComSinal, idempotencyKey, criadoEm: criadoEm ?? _relogio.GetUtcNow());

        if (ChaveJaExiste(idempotencyKey))
            return false;

        _db.Lancamentos.Add(lancamento);
        try
        {
            _db.SaveChanges();
        }
        catch (DbUpdateException)
        {
            // Corrida: outra execucao inseriu a mesma chave entre a consulta e o insert, e o
            // indice unico rejeitou. Tira o lancamento do contexto e confirma pela propria chave.
            _db.Entry(lancamento).State = EntityState.Detached;
            if (!ChaveJaExiste(idempotencyKey))
                throw; // a falha foi outra coisa
            return false;
        }
        return true;
    }

    private bool ChaveJaExiste(string idempotencyKey)
        => _db.Lancamentos.AsNoTracking().Any(x => x.IdempotencyKey == idempotencyKey);
}
