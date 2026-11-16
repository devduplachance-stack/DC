using DuplaChance.Shared.Domain;

namespace DuplaChance.Shared.Contracts;

// ===== CONTRATOS CONGELADOS ENTRE MODULOS (Semana 1) =====
// Mudar qualquer assinatura aqui custa retrabalho em cadeia. Trate como estavel.

/// <summary>Modulo de Ingestao -> resto do sistema. O nucleo so conhece esta porta, nunca o provedor.</summary>
public interface IOddsIngestionPort
{
    Price? ObterPrecoAtual(SelectionId selecao);
    bool MercadoAberto(MarketId mercado);
}

public enum RiskOutcome { Aceitar, Recusar, Descarregar }

public sealed record RiskDecision(RiskOutcome Resultado, string? Motivo = null)
{
    public static RiskDecision Aceitar() => new(RiskOutcome.Aceitar);
    public static RiskDecision Recusar(string motivo) => new(RiskOutcome.Recusar, motivo);
    public static RiskDecision Descarregar(string motivo) => new(RiskOutcome.Descarregar, motivo);
}

public sealed record BetContext(BetSlipInput Aposta, decimal OddTotal);

/// <summary>Modulo de Risco. Decide aceitar, recusar ou mandar ao descarrego, pelos limites configuraveis.</summary>
public interface IRiskEvaluator
{
    RiskDecision Avaliar(BetContext contexto);
}

/// <summary>Carteira / livro-caixa. Toda operacao carrega chave de idempotencia (nunca paga em dobro).</summary>
public interface IWalletService
{
    Money SaldoDisponivel(ClientId cliente);
    bool TemCredito(ClientId cliente, Money valor);
    void ReservarAposta(ClientId cliente, Money valor, string idempotencyKey);
}

/// <summary>Orquestrador (motor de aceitacao). Coordena odds -> risco -> carteira numa transacao local.</summary>
public interface IBetAcceptanceService
{
    PlacementResult Apostar(BetSlipInput aposta);
}
