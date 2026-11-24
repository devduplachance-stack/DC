namespace DuplaChance.Orquestrador;

// Respostas HTTP do modulo Orquestrador (DTOs da API, nao contratos entre modulos).
// A ordem dos parametros e a ordem das propriedades no JSON.

/// <summary>Corpo de erro dos endpoints do Orquestrador.</summary>
public sealed record ErroOrquestrador(string Motivo);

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

/// <summary>Bilhete, com as selecoes e a odd travada no aceite.</summary>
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
    IReadOnlyList<BilheteSelecaoResposta> Selecoes);

public sealed record BilheteSelecaoResposta(string Selecao, string Mercado, string Jogo, decimal Odd);

/// <summary>Estado do bilhete depois da liquidacao. Liquidou = false quando ja estava liquidado.</summary>
public sealed record LiquidacaoResposta(
    Guid BilheteId,
    bool Liquidou,
    string Status,
    decimal PremioCreditado,
    DateTimeOffset? LiquidadoEm);
