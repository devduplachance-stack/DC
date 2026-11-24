using DuplaChance.Seguranca;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DuplaChance.Carteira;

/// <summary>
/// Liberacao de credito pelo Gerente/Admin: lanca no livro-caixa (idempotente pela chave) e, so
/// quando lancou de fato, registra CreditoLiberado na auditoria. Reenviar a mesma liberacao nao
/// credita nem audita de novo.
/// </summary>
public sealed class CreditoService
{
    private readonly WalletService _carteira;
    private readonly IRegistroAuditoria _auditoria;
    private readonly ILogger _log;

    public CreditoService(WalletService carteira, IRegistroAuditoria auditoria, ILogger<CreditoService>? log = null)
    {
        _carteira = carteira;
        _auditoria = auditoria;
        _log = log ?? NullLogger<CreditoService>.Instance;
    }

    /// <summary>Devolve true se creditou agora; false se essa liberacao (idLiberacao) ja existia.</summary>
    public bool Liberar(Guid clientId, decimal valor, string idLiberacao, Ator ator, DateTimeOffset agora)
    {
        var lancou = _carteira.LiberarCredito(new ClientId(clientId), new Money(valor), $"credito:{idLiberacao}");
        if (lancou)
        {
            _auditoria.RegistrarAposAcao(new EventoAuditoria(
                AcaoAuditoria.CreditoLiberado, ator, clientId, null,
                new Dictionary<string, string?>
                {
                    ["valor"] = DetalheAuditoria.Dinheiro(valor),
                    ["idLiberacao"] = idLiberacao,
                },
                agora), _log);
        }
        return lancou;
    }
}
