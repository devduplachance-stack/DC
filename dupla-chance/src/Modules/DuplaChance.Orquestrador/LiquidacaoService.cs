using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DuplaChance.Orquestrador;

/// <summary>
/// Estado do bilhete depois da chamada. Liquidou = false quando o bilhete ja nao estava Aberto
/// (nada foi feito). PremioCreditado e o premio do bilhete Ganho; 0 para Perdido.
/// </summary>
public sealed record LiquidacaoResultado(
    Guid BilheteId,
    bool Liquidou,
    StatusBilhete Status,
    decimal PremioCreditado,
    DateTimeOffset? LiquidadoEm);

/// <summary>
/// Liquida um bilhete aberto a partir do resultado de cada selecao. O instante atual vem de fora.
/// Por ora so Won/Lost; selecao anulada (Void) e meio-ganho/meio-perdido ficam para depois.
/// </summary>
public sealed class LiquidacaoService
{
    private readonly OrquestradorDbContext _db;
    private readonly IWalletService _carteira;
    private readonly IRegistroAuditoria? _auditoria;
    private readonly ILogger _log;

    /// <param name="auditoria">Trilha de auditoria. Sem ela (testes de regra), nada e auditado.</param>
    public LiquidacaoService(
        OrquestradorDbContext db, IWalletService carteira,
        IRegistroAuditoria? auditoria = null, ILogger<LiquidacaoService>? log = null)
    {
        _db = db;
        _carteira = carteira;
        _auditoria = auditoria;
        _log = log ?? NullLogger<LiquidacaoService>.Instance;
    }

    /// <summary>
    /// Ganha so se TODAS as selecoes ganharam (na simples, a unica); qualquer selecao perdida
    /// perde o bilhete. Bilhete que nao esta Aberto: no-op, devolve o estado atual.
    /// Com ator (acao de Gerente/Admin), a liquidacao feita agora vai para a auditoria; o no-op nao.
    /// </summary>
    /// <param name="agora">Instante da liquidacao (pode ser retroativo): carimba bilhete e premio.</param>
    /// <param name="auditadoEm">Quando a acao foi feita, para a auditoria. Padrao: o proprio "agora".</param>
    public LiquidacaoResultado LiquidarBilhete(
        Guid bilheteId, IReadOnlyDictionary<SelectionId, SettlementResult> resultadoPorSelecao, DateTimeOffset agora,
        Ator? ator = null, DateTimeOffset? auditadoEm = null)
    {
        var bilhete = _db.Bilhetes.Include(b => b.Selecoes).FirstOrDefault(b => b.Id == bilheteId)
            ?? throw new KeyNotFoundException($"Bilhete {bilheteId} nao encontrado.");

        if (bilhete.Status != StatusBilhete.Aberto)
            return Estado(bilhete, liquidou: false);

        var ganhou = true;
        foreach (var selecao in bilhete.Selecoes)
        {
            if (!resultadoPorSelecao.TryGetValue(new SelectionId(selecao.SelectionId), out var resultado))
                throw new ArgumentException(
                    $"Falta o resultado da selecao {selecao.SelectionId}.", nameof(resultadoPorSelecao));

            ganhou &= resultado switch
            {
                SettlementResult.Won => true,
                SettlementResult.Lost => false,
                _ => throw new NotSupportedException(
                    $"Resultado {resultado} ainda nao e suportado na liquidacao (so Won/Lost)."),
            };
        }

        agora = agora.ToUniversalTime();
        if (ganhou)
        {
            // Credita antes de marcar: se o processo cair no meio, o bilhete segue Aberto e a
            // proxima tentativa repete a mesma chave, entao o premio entra uma unica vez.
            // O mesmo "agora" carimba o premio (CriadoEm) e o bilhete (LiquidadoEm): os dois caem
            // na mesma semana do fechamento, mesmo numa liquidacao retroativa.
            _carteira.CreditarPremio(
                new ClientId(bilhete.ClientId), new Money(bilhete.PremioPotencial), $"premio:{bilhete.Id}", agora);
            bilhete.MarcarGanho(agora);
        }
        else
        {
            bilhete.MarcarPerdido(agora);
        }

        _db.SaveChanges();
        var liquidado = Estado(bilhete, liquidou: true);

        if (ator is not null && _auditoria is not null)
        {
            _auditoria.RegistrarAposAcao(new EventoAuditoria(
                AcaoAuditoria.BilheteLiquidado, ator, bilhete.ClientId, bilhete.Id,
                new Dictionary<string, string?>
                {
                    ["resultado"] = liquidado.Status.ToString(),
                    ["premioCreditado"] = DetalheAuditoria.Dinheiro(liquidado.PremioCreditado),
                    ["selecoes"] = string.Join(", ", bilhete.Selecoes
                        .Select(s => $"{s.SelectionId}={resultadoPorSelecao[new SelectionId(s.SelectionId)]}")),
                    ["liquidadoEm"] = agora.ToString("O"),
                },
                auditadoEm ?? agora), _log);
        }
        return liquidado;
    }

    private static LiquidacaoResultado Estado(Bilhete b, bool liquidou) => new(
        b.Id, liquidou, b.Status,
        b.Status == StatusBilhete.Ganho ? b.PremioPotencial : 0m,
        b.LiquidadoEm);
}
