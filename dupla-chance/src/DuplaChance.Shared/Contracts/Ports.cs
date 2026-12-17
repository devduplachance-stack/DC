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

    /// <summary>
    /// Aditivo (cashout): probabilidade JUSTA (sem margem) atual da selecao, ou null sem preco aberto. Padrao: a que
    /// veio com o preco; a Ingestao sobrescreve com o de-vig proporcional do mercado quando a fonte nao a manda.
    /// </summary>
    decimal? ProbabilidadeJustaAtual(SelectionId selecao)
        => ObterPrecoAtual(selecao) is { Estado: PriceState.Open, ProbabilidadeJusta: > 0m and < 1m } p ? p.ProbabilidadeJusta : null;
}

public enum RiskOutcome { Aceitar, Recusar, Descarregar }

public sealed record RiskDecision(RiskOutcome Resultado, string? Motivo = null)
{
    public static RiskDecision Aceitar() => new(RiskOutcome.Aceitar);
    public static RiskDecision Recusar(string motivo) => new(RiskOutcome.Recusar, motivo);
    public static RiskDecision Descarregar(string motivo) => new(RiskOutcome.Descarregar, motivo);
}

/// <param name="OddsPorSelecao">ADITIVO: odd (da casa) de cada selecao avulsa do bilhete, para o limite por selecao.
/// Null = nao informado (o limite por selecao nao se aplica). Bloco same-game nao entra: a odd dele e combinada.</param>
public sealed record BetContext(BetSlipInput Aposta, decimal OddTotal, IReadOnlyList<decimal>? OddsPorSelecao = null);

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
    /// Credito de aposta devolvida: SO o void integral (jogo anulado, push total), stake inteiro de volta.
    /// Entra no extrato como "Aposta devolvida", nao como premio. (Acrescimo com implementacao padrao: quem
    /// implementa a interface e nao sobrescreve continua compilando e lanca como premio.)
    /// </summary>
    void CreditarDevolucao(ClientId cliente, Money valor, string idempotencyKey, DateTimeOffset liquidadoEm)
        => CreditarPremio(cliente, valor, idempotencyKey, liquidadoEm);

    /// <summary>
    /// Credito de liquidacao parcial: volta uma fracao do stake sem ser void integral (ex.: meia-derrota de
    /// linha de quarto). Entra no extrato como "Liquidacao". (Acrescimo com implementacao padrao, como
    /// CreditarDevolucao.)
    /// </summary>
    void CreditarLiquidacao(ClientId cliente, Money valor, string idempotencyKey, DateTimeOffset liquidadoEm)
        => CreditarPremio(cliente, valor, idempotencyKey, liquidadoEm);

    /// <summary>
    /// Credito do cashout (o cliente encerrou a aposta aberta pelo valor ofertado). Entra no extrato como "Cashout".
    /// Idempotente pela chave, como os outros. (Acrescimo com implementacao padrao, como CreditarDevolucao.)
    /// </summary>
    void CreditarCashout(ClientId cliente, Money valor, string idempotencyKey, DateTimeOffset em)
        => CreditarLiquidacao(cliente, valor, idempotencyKey, em);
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
    /// RESULTADO DO CLIENTE (nao da casa): soma de (retorno creditado - stake) dos bilhetes liquidados na
    /// janela (inicio, corte], pelo LiquidadoEm. Positivo = cliente ganhou (a casa paga); negativo = cliente
    /// perdeu (deve). Ganho contribui stake x (odd - 1); perdido -stake; void 0. O resultado da casa (GGR)
    /// e o oposto: stake - retorno.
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

/// <summary>
/// Como o jogo terminou. Cancelado/Abandonado: toda selecao do jogo e devolvida. Desistencia (tenis:
/// desistencia/W.O. com a partida em andamento; acrescimo): o Vencedor vai para o jogador que AVANCA
/// (JogoEncerrado.VencedorDesistencia) se ao menos 1 set foi completado, senao e devolvido; os mercados
/// de games (total/handicap) sao sempre devolvidos (a partida nao completou a duracao natural).
/// </summary>
public enum StatusEncerramento { Encerrado = 1, Cancelado = 2, Abandonado = 3, Desistencia = 4 }

/// <summary>
/// Fim de jogo com o placar final: gols no futebol, pontos nos esportes sem empate (NBA/NFL).
/// (Acrescimo: nenhum contrato acima mudou.)
/// </summary>
/// <param name="MercadosAnulados">Mercados anulados pela fonte (ex.: cancelado pelo provedor): as selecoes deles sao devolvidas. Null = nenhum.</param>
/// <param name="SetsCasa">
/// Tenis: sets vencidos pelo mandante (quem vence a partida e quem tem mais sets). No tenis, PlacarCasa e
/// PlacarFora sao a contagem de GAMES de cada jogador (totais e handicaps de games); o vencedor NAO sai dos
/// games (7-6 0-6 7-6 = 14 x 18 games, e vence quem fez 14). Null nos outros esportes. (Acrescimo.)
/// </param>
/// <param name="SetsFora">Tenis: sets vencidos pelo visitante. Null nos outros esportes.</param>
/// <param name="VencedorDesistencia">
/// Tenis, so com Status Desistencia: quem AVANCA ("casa" ou "fora"; o outro desistiu). Nesse caso os sets
/// sao os COMPLETOS ate a desistencia e o placar, os games jogados ate ali. Null nos demais. (Acrescimo.)
/// </param>
/// <param name="EncerradoEm">Quando o jogo terminou, se a fonte informar.</param>
/// <param name="IntervaloCasa">
/// Futebol: gols do mandante no 1o tempo (placar do intervalo), se a fonte informar; com ele, os mercados de tempo liquidam
/// pelo placar de cada periodo (2o tempo = final - intervalo). Null = sem intervalo: mercado de tempo vai a liquidacao
/// externa ou ao gerente. (Acrescimo.)
/// </param>
/// <param name="IntervaloFora">Futebol: gols do visitante no 1o tempo. Null sem intervalo. (Acrescimo.)</param>
public sealed record JogoEncerrado(
    FixtureId JogoId,
    int PlacarCasa,
    int PlacarFora,
    StatusEncerramento Status,
    IReadOnlyCollection<MarketId>? MercadosAnulados = null,
    DateTimeOffset? EncerradoEm = null,
    int? SetsCasa = null,
    int? SetsFora = null,
    string? VencedorDesistencia = null,
    int? IntervaloCasa = null,
    int? IntervaloFora = null);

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

// ===== ADITIVO (Fase 2, odds-api.io): liquidacao externa da cauda longa =====

/// <summary>Uma selecao a gradar fora: Ref ecoado de volta (id da selecao no bilhete).</summary>
public sealed record SelecaoGradeExterna(
    string Ref, string FixtureId, string TipoMercado, string Opcao, string? NomeMercado = null);

/// <summary>
/// Veredito externo de uma selecao. Resultado null = sem veredito (pendente ou ingradavel). Final = pode
/// parar de perguntar. Ingradavel + Final = vai para o gerente (liquidacao manual).
/// </summary>
public sealed record GradeExterna(
    string Ref, SettlementResult? Resultado, bool Final, bool Ingradavel = false, string? Motivo = null);

/// <summary>
/// Liquidacao de mercados que o placar nao resolve (escanteios, cartoes, props) por um provedor externo.
/// Sem implementacao registrada, nada muda: esses mercados seguem aguardando o gerente.
/// </summary>
public interface ILiquidacaoExternaPort
{
    /// <summary>Esse mercado desse jogo e liquidado por fora?</summary>
    bool Atende(string fixtureId, string tipoMercado);

    /// <summary>Gradea um lote (o provedor quebra em chamadas); um veredito por selecao pedida, na ordem.</summary>
    Task<IReadOnlyList<GradeExterna>> GradarAsync(IReadOnlyList<SelecaoGradeExterna> selecoes, CancellationToken ct);
}

// ===== ADITIVO: Criar Aposta (same-game, futebol, pre-jogo) =====

/// <summary>Uma perna cotada: ids da casa, a odd de referencia (a da perna sozinha, so para exibir) e a descricao.</summary>
public sealed record PernaCriarAposta(
    SelectionId SelectionId, MarketId MarketId, decimal OddReferencia, string? NomeMercado, string? Rotulo, decimal? Linha);

/// <summary>
/// Cotacao de um Criar Aposta: odd OFERTADA (com o fator global), odd base (antes do fator), probabilidade conjunta
/// do modelo de gols, margem aplicada e os parametros do modelo (gravados no bilhete para re-precificar se uma perna
/// for anulada).
/// </summary>
public sealed record CotacaoCriarAposta(
    FixtureId Jogo, decimal Odd, decimal OddBase, decimal Probabilidade, decimal Margem, ParametrosModeloGols Modelo,
    IReadOnlyList<PernaCriarAposta> Pernas, string? Mandante, string? Visitante, string? Competicao, DateTimeOffset Inicio);

/// <summary>Cotacao ou o motivo da recusa (perna fora do escopo, jogos diferentes, pernas incompativeis...).</summary>
public sealed record ResultadoCriarAposta(CotacaoCriarAposta? Cotacao, string? Motivo);

/// <summary>Precificador do Criar Aposta (Ingestao). Valida e cota as pernas server-side; nunca multiplica odds.</summary>
public interface ICriarApostaPort
{
    ResultadoCriarAposta Cotar(IReadOnlyList<SelectionId> pernas);
}

// ===== ADITIVO (CLV): probabilidade justa de FECHAMENTO de uma selecao (o ultimo preco pre-jogo antes do inicio). =====

/// <summary>
/// Fechamento (closing line) por selecao: a probabilidade justa (sem margem) do ultimo preco PRE-JOGO publicado antes
/// do inicio do jogo. Null = desconhecido (fonte que nao publica prob. justa, ou processo reiniciado depois do inicio).
/// </summary>
public interface IFechamentoPort
{
    decimal? ProbabilidadeJustaDeFechamento(SelectionId selecao);
}

/// <summary>Linha de fechamento do CLV: prob. justa do ultimo preco pre-jogo de uma selecao, congelada no inicio do jogo.</summary>
public sealed record FechamentoSelecao(SelectionId Selecao, MarketId Mercado, FixtureId Jogo, decimal ProbJusta, DateTimeOffset InicioJogo);

/// <summary>
/// Captura do fechamento para persistir (CLV duravel): as linhas de fechamento dos jogos que JA comecaram (inicio &lt;=
/// agora), cujo valor nao muda mais (preco ao vivo nao altera o fechamento). Quem persiste grava uma vez por selecao.
/// </summary>
public interface ICapturaFechamentoPort
{
    IReadOnlyList<FechamentoSelecao> FechamentosDeJogosIniciados(DateTimeOffset agora);
}

/// <summary>
/// Cobertura do modelo de gols no ultimo ciclo pre-jogo do feed: jogos de futebol pre-jogo avaliados, quantos tiveram o
/// modelo calibrado e, dos que nao, por que (sem 1x2 justo / sem linha .5 de total).
/// </summary>
public sealed record CoberturaModeloGols(int JogosFutebolPreJogo, int ComModelo, int SemUmXDois, int SemLinhaMeia, DateTimeOffset Em);

/// <summary>Leitura da cobertura do modelo de gols (null = nenhum ciclo do feed real ainda).</summary>
public interface ICoberturaModeloPort
{
    CoberturaModeloGols? Atual();
}

/// <summary>Perna de uma oferta turbinada: a odd ofertada normal (com a versao do preco) e a odd turbinada honrada no aceite.</summary>
public sealed record PernaTurbinada(FixtureId Jogo, MarketId Mercado, SelectionId Selecao, decimal OddOriginal, long Versao, decimal OddTurbinada);

/// <summary>
/// "Odds Turbinadas" (promo/loss-leader): aposta simples ou multipla montada por regra sobre jogos das ligas principais,
/// com a odd ofertada multiplicada por um fator (clampada nos tetos). Id deterministico: muda quando muda qualquer preco.
/// </summary>
public sealed record OfertaTurbinada(string Id, string Titulo, string Criterio, IReadOnlyList<PernaTurbinada> Pernas,
    decimal OddOriginal, decimal OddTurbinada, decimal Fator, decimal ValorMaximo,
    // aditivo (same-game): o combo e UM jogo, precificado pela probabilidade conjunta do modelo de gols. Probabilidade =
    // P(todas ganham | nenhuma devolve); Margem = a implicita na odd turbinada (1/(P x odd) - 1), usada para re-precificar
    // o bloco se uma perna anular; Hold = 1 - P x OddTurbinada (a vantagem da casa depois do boost).
    ParametrosModeloGols? Modelo = null, decimal? Probabilidade = null, decimal? Margem = null, decimal? Hold = null);

/// <summary>
/// Aposta sugerida de um jogo (aditivo): combo same-game montado pelo modelo, sem boost (Fator 1), com hold alvo da casa.
/// O aceite honra a odd da oferta vigente pelo mesmo caminho da turbinada (ITurbinadasPort.Vigente).
/// </summary>
public interface ISugestaoJogoPort
{
    OfertaTurbinada? Sugerida(FixtureId jogo);
}

/// <summary>Ofertas turbinadas vigentes (o aceite honra a odd turbinada so de oferta que ainda vale, com os precos de agora).</summary>
public interface ITurbinadasPort
{
    IReadOnlyList<OfertaTurbinada> Vigentes();
    OfertaTurbinada? Vigente(string id);
}


/// <summary>
/// Aditivo (jogo responsavel): controles que o PROPRIO cliente definiu, ja efetivos no instante pedido (afrouxamento
/// ainda em espera nao conta). Null = sem autoexclusao e sem limites. Implementado pela Carteira; o orquestrador
/// consulta no aceite.
/// </summary>
/// <param name="AutoexcluidoAte">Ate quando nenhuma aposta e aceita; null ou passado = sem autoexclusao.</param>
/// <param name="LimitePorAposta">Valor maximo de uma aposta; null = sem limite.</param>
/// <param name="LimitePerda">Perda liquida maxima (stakes - retornos) na janela movel de PeriodoPerdaDias; null = sem limite.</param>
/// <param name="PeriodoPerdaDias">Janela do limite de perda: 1 (dia), 7 (semana) ou 30 (mes).</param>
public sealed record ControleJogoCliente(DateTimeOffset? AutoexcluidoAte, decimal? LimitePorAposta, decimal? LimitePerda, int PeriodoPerdaDias);

/// <summary>Aditivo: leitura dos controles de jogo responsavel do cliente (Carteira -> Orquestrador).</summary>
public interface IControleJogoPort
{
    ControleJogoCliente? Obter(ClientId cliente, DateTimeOffset agora);
}

/// <summary>Aditivo (jogo responsavel): perda liquida do cliente desde um instante, implementada pelo Orquestrador.</summary>
public interface IPerdaClientePort
{
    /// <summary>
    /// Soma de (stake - retorno) dos bilhetes CRIADOS depois de 'desde'. Bilhete aberto conta o stake inteiro (pode
    /// ser perdido); ganho abate. Negativo = o cliente esta ganhando no periodo.
    /// </summary>
    Money PerdaLiquida(ClientId cliente, DateTimeOffset desde);
}
