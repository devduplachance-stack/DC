using DuplaChance.Shared.Contracts;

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
    AoVivoResposta? AoVivo = null,
    string? Competicao = null); // aditivo: sport_key do catalogo ("soccer_epl"): casa com Vitrine:LigasPrincipais

/// <summary>Vitrine: whitelist ordenada das ligas principais (sport_key; "*" = prefixo) e as odds turbinadas vigentes.</summary>
public sealed record VitrineResposta(IReadOnlyList<string> LigasPrincipais, IReadOnlyList<OfertaTurbinadaResposta> Turbinadas);

/// <summary>Uma oferta turbinada: odd original (riscada) e a turbinada; pernas com as duas odds.</summary>
public sealed record OfertaTurbinadaResposta(string Id, string Titulo, string Criterio, decimal OddOriginal, decimal OddTurbinada,
    decimal Fator, decimal ValorMaximo, IReadOnlyList<PernaTurbinadaResposta> Pernas,
    string? Jogo = null); // aditivo: o combo e same-game (um jogo so); Fator 1 = aposta sugerida, sem boost

public sealed record PernaTurbinadaResposta(string Jogo, string Mercado, string Selecao, string Rotulo, string NomeMercado,
    string DescricaoJogo, decimal OddOriginal, decimal OddTurbinada, long Versao);

/// <summary>
/// Estado ao vivo REAL (odds-api.io pelo WebSocket): placar, minuto/segundos (contados para frente entre os
/// clocks do servidor enquanto o relogio corre) e se os mercados estao suspensos por gol. Null nas outras fontes.
/// </summary>
public sealed record AoVivoResposta(int? PlacarCasa, int? PlacarFora, int? Minuto, int? SegundosJogados, bool? RelogioRodando, bool Suspenso);

/// <param name="AoVivo">Mercado precificado ao vivo (pode suspender e reabrir). false = pre-jogo: num jogo ao vivo ele
/// fica fechado para sempre (o front o esconde).</param>
public sealed record PrecosMercadoResposta(
    string Mercado,
    string Nome,
    bool Aberto,
    IReadOnlyList<PrecosSelecaoResposta> Selecoes,
    bool AoVivo = false);

/// <summary>Odd, estado e versao sao nulos quando a selecao nao tem preco no book.</summary>
public sealed record PrecosSelecaoResposta(
    string Selecao,
    string Rotulo,
    decimal? Odd,
    string? Estado,
    long? Versao);

/// <summary>Corpo do POST /api/ingestao/criar-aposta/cotar: ids das selecoes (todas do mesmo jogo).</summary>
public sealed record CotarCriarApostaRequest(List<string>? Selecoes);

public sealed record PernaCriarApostaResposta(string Selecao, string Mercado, string? NomeMercado, string? Rotulo, decimal OddReferencia);

/// <summary>Odd combinada (com o fator global) ou o motivo da recusa (422).</summary>
public sealed record CotacaoCriarApostaResposta(
    string? Jogo, decimal? Odd, decimal? Probabilidade, decimal? ProdutoIngenuo, List<PernaCriarApostaResposta> Pernas, string? Motivo)
{
    public static CotacaoCriarApostaResposta De(ResultadoCriarAposta r) => r.Cotacao is not { } c
        ? new(null, null, null, null, [], r.Motivo)
        : new(c.Jogo.Value, c.Odd, c.Probabilidade,
            Math.Round(c.Pernas.Aggregate(1m, (a, p) => a * p.OddReferencia), 2),
            c.Pernas.Select(p => new PernaCriarApostaResposta(p.SelectionId.Value, p.MarketId.Value, p.NomeMercado, p.Rotulo, p.OddReferencia)).ToList(),
            null);
}

/// <summary>Esporte do menu: Quantidade = 0 fica "em breve" no front.</summary>
/// <summary>Jogos do esporte no book; AoVivo = quantos estao em andamento agora (menu "Ao vivo").</summary>
public sealed record EsporteResposta(string Esporte, int Quantidade, int AoVivo = 0);

/// <summary>Liga para navegar. Id vai em /api/ingestao/precos?liga= (sport_key, ou "liga:{pais}|{liga}" sem ele).</summary>
public sealed record LigaResposta(string Id, string Nome, string? Pais, string? LogoUrl, string Esporte, int Quantidade);

/// <summary>
/// Landing de um esporte: ligas populares, Odds Turbinadas (so futebol) e os ids dos jogos em destaque (os precos vem de
/// /api/ingestao/precos?jogo=...). Nada de board inteiro.
/// </summary>
public sealed record LandingEsporteResposta(string Esporte, int Quantidade, IReadOnlyList<LigaResposta> LigasPopulares,
    IReadOnlyList<OfertaTurbinadaResposta> Turbinadas, IReadOnlyList<string> Destaque, int AoVivo);

/// <summary>Resultado da busca: Tipo "jogo" (Id = jogo, abre a pagina do jogo) ou "liga" (Id = liga, abre os jogos dela).</summary>
public sealed record ResultadoBuscaResposta(string Tipo, string Id, string Titulo, string? Subtitulo, DateTimeOffset? Inicio, string Esporte);
