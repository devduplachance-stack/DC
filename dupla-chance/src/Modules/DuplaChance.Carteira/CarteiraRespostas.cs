namespace DuplaChance.Carteira;

// Respostas HTTP do modulo Carteira (DTOs da API, nao contratos entre modulos).
// A ordem dos parametros e a ordem das propriedades no JSON.

/// <summary>Corpo de erro dos endpoints da Carteira.</summary>
public sealed record ErroCarteira(string Motivo);

/// <summary>Saldo do cliente, derivado do livro-caixa.</summary>
public sealed record SaldoResposta(Guid ClienteId, decimal Saldo);

/// <summary>Resultado do fechamento de uma semana do cliente.</summary>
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
    string NovoEstado);

/// <summary>Pendencia criada no fechamento (cliente ficou devendo).</summary>
public sealed record PendenciaResposta(
    long Id,
    decimal Valor,
    DateTimeOffset CriadaEm,
    DateTimeOffset Prazo,
    string Status);
