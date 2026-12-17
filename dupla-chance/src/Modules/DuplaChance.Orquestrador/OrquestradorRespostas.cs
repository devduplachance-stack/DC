using DuplaChance.Shared.Contracts;
namespace DuplaChance.Orquestrador;

// Respostas HTTP do modulo Orquestrador (DTOs da API, nao contratos entre modulos).
// A ordem dos parametros e a ordem das propriedades no JSON.

/// <summary>Corpo de erro dos endpoints do Orquestrador: Motivo legivel e Codigo estavel (CodigosErro).</summary>
public sealed record ErroOrquestrador(string Motivo, string Codigo = CodigosErro.RequisicaoInvalida);

/// <summary>
/// Resultado de uma aposta. Status: Aceita, EnviadaParaDescarrego (aceita e marcada para a mesa de
/// risco) ou Recusada (com Motivo; bilhete, odd e premio nulos). Volta 200 quando aceita e 422 quando recusada.
/// </summary>
public sealed record ApostaResposta(
    string Status,
    Guid? BilheteId,
    decimal? OddTotal,
    decimal? PremioPotencial,
    bool MesaDeRisco,
    string? Motivo);

/// <summary>
/// Bilhete, com as selecoes e a odd travada no aceite. Status: Aberto, Ganho, Perdido ou Devolvido.
/// ValorPago: retorno creditado na liquidacao (null enquanto Aberto).
/// </summary>
public sealed record BilheteResposta(
    Guid Id,
    Guid ClienteId,
    string Tipo,
    decimal Valor,
    decimal OddTotal,
    decimal PremioPotencial,
    string Status,
    bool MesaDeRisco,
    DateTimeOffset CriadoEm,
    DateTimeOffset? LiquidadoEm,
    IReadOnlyList<BilheteSelecaoResposta> Selecoes,
    decimal? ValorPago = null);

/// <summary>
/// Selecao do bilhete, autossuficiente: nomes, mercado, rotulo e linha congelados no aceite (null em
/// bilhete antigo que o book ja nao tinha). Resultado (Won, Lost, Void, HalfWon ou HalfLost) e o placar
/// final: null enquanto o jogo nao terminou. AguardandoManual: o jogo terminou mas o mercado nao e
/// liquidavel automaticamente; o gerente resolve na liquidacao manual. EncerramentoJogo: como o jogo da
/// selecao terminou quando NAO foi o fim normal (Cancelado, Abandonado ou Desistencia), para a tela
/// explicar o desfecho (ex.: games devolvidos por desistencia); null no fim normal ou em aberto.
/// </summary>
public sealed record BilheteSelecaoResposta(
    string Selecao, string Mercado, string Jogo, decimal Odd,
    string? Resultado = null, int? PlacarCasa = null, int? PlacarFora = null,
    string? Mandante = null, string? Visitante = null, string? Competicao = null,
    string? NomeMercado = null, string? RotuloSelecao = null, decimal? Linha = null, bool AguardandoManual = false,
    string? EncerramentoJogo = null,
    int? PernaSameGame = null,  // aditivo: bloco same-game (Criar aposta) a que a selecao pertence; null = perna simples
    decimal? OddPerna = null);  // aditivo: odd combinada do bloco

/// <summary>Estado do bilhete depois da liquidacao. Liquidou = false quando ja estava liquidado.</summary>
public sealed record LiquidacaoResposta(
    Guid BilheteId,
    bool Liquidou,
    string Status,
    decimal PremioCreditado,
    DateTimeOffset? LiquidadoEm);

/// <summary>
/// Cotacao de cashout (GET /api/bilhetes/{id}/cashout). Disponivel: Valor e Versao (mande os dois no POST).
/// Indisponivel: Motivo (perna perdida, mercado suspenso, jogo encerrando/sem preco, aposta ja encerrada) e o front
/// esconde o botao.
/// </summary>
public sealed record CashoutResposta(bool Disponivel, decimal? Valor, string? Versao, string? Motivo)
{
    public static CashoutResposta De(CotacaoCashout c) => new(c.Disponivel, c.Valor, c.Versao, c.Motivo);
}

/// <summary>Cashout feito: o bilhete fica Cashout, ValorPago creditado, e o saldo novo.</summary>
public sealed record CashoutExecutadoResposta(Guid BilheteId, string Status, decimal ValorPago, decimal Saldo);

/// <summary>Cashout recusado (422): "valor mudou" (com a cotacao nova para o cliente confirmar de novo) ou indisponivel.</summary>
public sealed record CashoutRecusadoResposta(string Motivo, CashoutResposta? NovaCotacao);
