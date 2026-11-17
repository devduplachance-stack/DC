using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Carteira;

/// <summary>
/// Implementa a porta de conta para os outros modulos (o orquestrador pergunta antes de aceitar
/// uma aposta). Quem ainda nao tem registro de conta e tratado como Ativa (especificacao, caso 1).
/// </summary>
public sealed class ContaConsulta : IContaPort
{
    private readonly CarteiraDbContext _db;
    public ContaConsulta(CarteiraDbContext db) => _db = db;

    public bool PodeApostar(ClientId cliente)
        => !_db.Contas.Any(c => c.ClientId == cliente.Value && c.Estado == EstadoConta.Bloqueada);
}
