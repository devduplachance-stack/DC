namespace DuplaChance.Ingestao;

// Respostas HTTP do modulo de Ingestao (DTOs da API, nao contratos entre modulos).
// A ordem dos parametros e a ordem das propriedades no JSON.

/// <summary>
/// Um jogo do price book, com os mercados e os precos vigentes. Os metadados (Liga em diante) sao
/// opcionais e espelham o API-Football (ver Fixture no Shared); null = o feed nao informou. Para agrupar
/// a vitrine por campeonato, use o par Pais + Liga; a lista continua ordenada por Inicio.
/// </summary>
/// <param name="Liga">league.name.</param>
/// <param name="Pais">league.country.</param>
/// <param name="Rodada">league.round.</param>
/// <param name="LigaLogoUrl">URL do escudo da liga. Hoje null: o front mostra o monograma.</param>
/// <param name="MandanteLogoUrl">Escudo do mandante: caminho RELATIVO da propria API ("/api/escudos/{slug}"); o cliente resolve contra a URL da API. 404 ou null: monograma.</param>
/// <param name="VisitanteLogoUrl">Escudo do visitante: caminho RELATIVO da propria API ("/api/escudos/{slug}"). 404 ou null: monograma.</param>
/// <param name="Estadio">fixture.venue.name.</param>
/// <param name="Cidade">fixture.venue.city.</param>
/// <param name="Arbitro">Nome do arbitro (fixture.referee, parte antes da virgula).</param>
/// <param name="ArbitroPais">Nacionalidade do arbitro (fixture.referee, parte depois da virgula; ex.: "BRA").</param>
/// <param name="Esporte">"futebol", "basquete" ou "futebol-americano" (ver Esportes). Basquete e futebol americano
/// nao tem empate: o mercado principal e o "vencedor", de 2 selecoes.</param>
public sealed record PrecosJogoResposta(
    string Jogo,
    string Mandante,
    string Visitante,
    DateTimeOffset Inicio,
    string Status,
    IReadOnlyList<PrecosMercadoResposta> Mercados,
    string? Liga = null,
    string? Pais = null,
    string? Rodada = null,
    string? LigaLogoUrl = null,
    string? MandanteLogoUrl = null,
    string? VisitanteLogoUrl = null,
    string? Estadio = null,
    string? Cidade = null,
    string? Arbitro = null,
    string? ArbitroPais = null,
    string Esporte = Esportes.Futebol,
    AoVivoResposta? AoVivo = null);

/// <summary>
/// Estado ao vivo REAL (odds-api.io pelo WebSocket): placar, minuto/segundos (contados para frente entre os
/// clocks do servidor enquanto o relogio corre) e se os mercados estao suspensos por gol. Null nas outras fontes.
/// </summary>
public sealed record AoVivoResposta(int? PlacarCasa, int? PlacarFora, int? Minuto, int? SegundosJogados, bool? RelogioRodando, bool Suspenso);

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
