using DuplaChance.Shared.Domain;

namespace DuplaChance.Shared.Contracts;

// ===== CONTRATOS CONGELADOS ENTRE MODULOS (Semana 1) =====
// Mudar qualquer assinatura aqui custa retrabalho em cadeia. Trate como estavel.

/// <summary>Modulo de Ingestao -> resto do sistema. O nucleo so conhece esta porta, nunca o provedor.</summary>
public interface IOddsIngestionPort
{
    Price? ObterPrecoAtual(SelectionId selecao);
    bool MercadoAberto(MarketId mercado);

    /// <summary>Mercado e jogo reais da selecao, ou null se a selecao nao existe no catalogo.</summary>
    SelectionLink? ObterVinculo(SelectionId selecao);
}

public enum RiskOutcome { Aceitar, Recusar, Descarregar }

public sealed record RiskDecision(RiskOutcome Resultado, string? Motivo = null)
{
    public static RiskDecision Aceitar() => new(RiskOutcome.Aceitar);
    public static RiskDecision Recusar(string motivo) => new(RiskOutcome.Recusar, motivo);
    public static RiskDecision Descarregar(string motivo) => new(RiskOutcome.Descarregar, motivo);
}

public sealed record BetContext(BetSlipInput Aposta, decimal OddTotal);

/// <summary>
/// Modulo de Risco. Tres vereditos: Recusar (passou de um limite duro), Descarregar (aceitavel,
/// mas arriscada: aceita e vai para a mesa de risco) ou Aceitar.
/// </summary>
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
    /// <param name="liquidadoEm">Instante da liquidacao do bilhete: vira o CriadoEm do lancamento de premio.</param>
    void CreditarPremio(ClientId cliente, Money valor, string idempotencyKey, DateTimeOffset liquidadoEm);
}

/// <summary>Estado da conta, implementado pela Carteira. So a conta Bloqueada nao pode apostar.</summary>
public interface IContaPort
{
    bool PodeApostar(ClientId cliente);
}

/// <summary>
/// Leitura dos bilhetes para o fechamento semanal, implementada pelo Orquestrador.
/// </summary>
public interface IBilheteConsulta
{
    /// <summary>Soma dos valores apostados (stake) dos bilhetes que estavam Abertos no corte.</summary>
    Money SomaStakesAbertos(ClientId cliente, DateTimeOffset corte);

    /// <summary>
    /// Soma de (premio - stake) dos bilhetes liquidados na janela (inicio, corte], pelo LiquidadoEm.
    /// Ganho contribui stake x (odd - 1); perdido contribui -stake.
    /// </summary>
    Money ResultadoLiquidado(ClientId cliente, DateTimeOffset inicio, DateTimeOffset corte);
}

/// <summary>Orquestrador (motor de aceitacao). Coordena odds -> risco -> carteira numa transacao local.</summary>
public interface IBetAcceptanceService
{
    PlacementResult Apostar(BetSlipInput aposta);
}

/// <summary>
/// Ajuste global das odds oferecidas (fator percentual do admin), implementado pelo BackOffice e
/// aplicado pela Ingestao no ultimo passo da precificacao: a odd que o site mostra e a que a aceitacao
/// confere saem do mesmo ponto. (Acrescimo: nenhum contrato acima mudou.)
/// </summary>
public interface IAjusteOddsPort
{
    /// <summary>Odd oferecida a partir da odd base do book.</summary>
    decimal Ajustar(decimal oddBase);

    /// <summary>O fator mudou: toda odd ofertada mudou (a Ingestao reemite os precos em tempo real).</summary>
    event Action? Alterado;
}
