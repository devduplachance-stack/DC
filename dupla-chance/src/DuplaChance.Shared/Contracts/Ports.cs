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

    /// <summary>
    /// Credito de aposta devolvida (anulada, push, ou a parte devolvida de uma linha de quarto): entra no
    /// extrato como "Aposta devolvida", nao como premio. (Acrescimo com implementacao padrao: quem
    /// implementa a interface e nao sobrescreve continua compilando e lanca como premio.)
    /// </summary>
    void CreditarDevolucao(ClientId cliente, Money valor, string idempotencyKey, DateTimeOffset liquidadoEm)
        => CreditarPremio(cliente, valor, idempotencyKey, liquidadoEm);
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

/// <summary>Como o jogo terminou. Cancelado/Abandonado: toda selecao do jogo e devolvida.</summary>
public enum StatusEncerramento { Encerrado = 1, Cancelado = 2, Abandonado = 3 }

/// <summary>
/// Fim de jogo com o placar final: gols no futebol, pontos nos esportes sem empate (NBA/NFL).
/// (Acrescimo: nenhum contrato acima mudou.)
/// </summary>
/// <param name="MercadosAnulados">Mercados anulados pela fonte (ex.: cancelado pelo provedor): as selecoes deles sao devolvidas. Null = nenhum.</param>
/// <param name="EncerradoEm">Quando o jogo terminou, se a fonte informar.</param>
public sealed record JogoEncerrado(
    FixtureId JogoId,
    int PlacarCasa,
    int PlacarFora,
    StatusEncerramento Status,
    IReadOnlyCollection<MarketId>? MercadosAnulados = null,
    DateTimeOffset? EncerradoEm = null);

/// <summary>
/// Fonte de resultados (fim de jogo), implementada pela Ingestao: hoje o encerrador do simulador ao
/// vivo; depois, o adapter do feed real (canal de placar/status) publica o mesmo evento. Quem liquida
/// (Orquestrador) so assina esta porta. O assinante tem de ser rapido (so enfileira).
/// (Acrescimo: nenhum contrato acima mudou.)
/// </summary>
public interface IFonteResultado
{
    event Action<JogoEncerrado>? JogoEncerrado;
}
