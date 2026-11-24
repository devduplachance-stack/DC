namespace DuplaChance.Ingestao;

// Respostas HTTP do modulo de Ingestao (DTOs da API, nao contratos entre modulos).
// A ordem dos parametros e a ordem das propriedades no JSON.

/// <summary>Um jogo do price book, com os mercados e os precos vigentes.</summary>
public sealed record PrecosJogoResposta(
    string Jogo,
    string Mandante,
    string Visitante,
    DateTimeOffset Inicio,
    string Status,
    IReadOnlyList<PrecosMercadoResposta> Mercados);

public sealed record PrecosMercadoResposta(
    string Mercado,
    string Nome,
    bool Aberto,
    IReadOnlyList<PrecosSelecaoResposta> Selecoes);

/// <summary>Odd, estado e versao sao nulos quando a selecao nao tem preco no book.</summary>
public sealed record PrecosSelecaoResposta(
    string Selecao,
    string Rotulo,
    decimal? Odd,
    string? Estado,
    long? Versao);
