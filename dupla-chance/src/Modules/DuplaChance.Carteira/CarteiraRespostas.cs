using DuplaChance.Shared.Contracts;
namespace DuplaChance.Carteira;

// Respostas HTTP do modulo Carteira (DTOs da API, nao contratos entre modulos).
// A ordem dos parametros e a ordem das propriedades no JSON.

/// <summary>Corpo de erro dos endpoints da Carteira: Motivo legivel e Codigo estavel (CodigosErro).</summary>
public sealed record ErroCarteira(string Motivo, string Codigo = CodigosErro.RequisicaoInvalida);

/// <summary>Saldo do cliente, derivado do livro-caixa.</summary>
public sealed record SaldoResposta(Guid ClienteId, decimal Saldo);

/// <summary>
/// Estado da conta para as telas. Bloqueio traz o ultimo bloqueio manual quando a conta esta
/// Bloqueada (null em outros estados ou se o bloqueio veio do vencimento de pendencia).
/// </summary>
public sealed record ContaResposta(Guid ClienteId, string Estado, bool PodeApostar, BloqueioResposta? Bloqueio);

/// <summary>
/// Ultimo bloqueio manual. Motivo, BloqueadoPor e BloqueadoPorEmail so vao para Gerente/Admin: o
/// motivo e uma anotacao interna da casa; o cliente ve apenas que esta bloqueado e desde quando.
/// BloqueadoPorEmail e null em registros antigos (a tela cai de volta para BloqueadoPor).
/// BloqueadoPorSistema: true no bloqueio automatico (pendencia vencida), false no manual; null para o cliente.
/// </summary>
public sealed record BloqueioResposta(
    DateTimeOffset Em, string? Motivo, Guid? BloqueadoPor, string? BloqueadoPorEmail, bool? BloqueadoPorSistema)
{
    public static BloqueioResposta De(RegistroBloqueio b, bool gestao) => gestao
        ? new(b.Em, b.Motivo, b.UsuarioId, b.UsuarioEmail, b.UsuarioId == Seguranca.Ator.Sistema.UsuarioId)
        : new(b.Em, null, null, null, null);
}

/// <summary>Corpo de POST /api/carteira/{clienteId}/bloquear (motivo obrigatorio) e /desbloquear (opcional).</summary>
public sealed record MotivoRequest(string? Motivo);

/// <summary>
/// Resultado do fechamento de uma semana do cliente. ResultadoSemana e o RESULTADO DO CLIENTE (retorno -
/// stake; positivo = a casa paga APagar). ResultadoCasa e o da casa (GGR), sempre o oposto: negativo na
/// semana em que o cliente ganha.
/// </summary>
public sealed record FechamentoResposta(
    Guid ClienteId,
    DateTimeOffset InicioSemana,
    DateTimeOffset Corte,
    string? Aviso,
    bool Fechou,
    decimal ResultadoSemana,
    decimal APagar,
    decimal SomaAbertos,
    decimal SaldoAposCorte,
    PendenciaResposta? Pendencia,
    string NovoEstado,
    decimal ResultadoCasa = 0m);

/// <summary>Pendencia criada no fechamento (cliente ficou devendo).</summary>
public sealed record PendenciaResposta(
    long Id,
    decimal Valor,
    DateTimeOffset CriadaEm,
    DateTimeOffset Prazo,
    string Status);

/// <summary>
/// Um lancamento do extrato. Tipo: CreditoLiberado, Aposta, Premio, ApostaDevolvida, Estorno,
/// AjusteGerente ou ZeragemFechamento. Valor com sinal (+ credito, - debito). BilheteId: o bilhete
/// do lancamento (aposta, premio ou devolucao), quando houver.
/// </summary>
public sealed record LancamentoResposta(long Id, string Tipo, decimal Valor, DateTimeOffset CriadoEm, Guid? BilheteId);

/// <summary>
/// Jogo responsavel do cliente. Limites null = sem limite. PerdaNoPeriodo: perda liquida (stakes - retornos) na janela
/// do limite de perda, ate agora; DisponivelNoPeriodo: quanto ainda cabe (null sem limite de perda). Pendente: um
/// afrouxamento aguardando a espera (null se nao ha).
/// </summary>
public sealed record JogoResponsavelResposta(
    bool Autoexcluido,
    DateTimeOffset? AutoexcluidoAte,
    decimal? LimitePorAposta,
    decimal? LimitePerda,
    int PeriodoPerdaDias,
    decimal PerdaNoPeriodo,
    decimal? DisponivelNoPeriodo,
    LimitesPendentesResposta? Pendente);

/// <summary>Afrouxamento pendente. Null num campo = sem mudanca; RemoverX = o limite sera retirado.</summary>
public sealed record LimitesPendentesResposta(
    decimal? LimitePorAposta, bool RemoverLimitePorAposta, decimal? LimitePerda, bool RemoverLimitePerda, int? PeriodoPerdaDias,
    DateTimeOffset VigoraEm);

/// <summary>Corpo do PUT /api/carteira/jogo-responsavel/limites. Null = sem limite.</summary>
public sealed record LimitesJogoRequest(decimal? LimitePorAposta, decimal? LimitePerda, int? PeriodoPerdaDias);

/// <summary>Corpo do POST /api/carteira/jogo-responsavel/autoexclusao: 1, 7 ou 30 dias.</summary>
public sealed record AutoexclusaoRequest(int Dias);
