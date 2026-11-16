using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Carteira;

/// <summary>
/// Saldo derivado do livro-caixa. Semana 2: ligar ao CarteiraDbContext e aos limites de credito do gerente.
/// </summary>
public sealed class WalletService : IWalletService
{
    private readonly CarteiraDbContext _db;
    public WalletService(CarteiraDbContext db) => _db = db;

    public Money SaldoDisponivel(ClientId cliente)
        => throw new NotImplementedException("Semana 2: somar lancamentos do cliente para derivar o saldo.");

    public bool TemCredito(ClientId cliente, Money valor)
        => throw new NotImplementedException("Semana 2: comparar saldo + limite de credito com o valor.");

    public void ReservarAposta(ClientId cliente, Money valor, string idempotencyKey)
        => throw new NotImplementedException("Semana 2-3: inserir lancamento de aposta (idempotente) na transacao.");
}
