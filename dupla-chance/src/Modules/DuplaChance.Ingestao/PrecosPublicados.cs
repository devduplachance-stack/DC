using DuplaChance.Ingestao.Escudos;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>
/// A resposta do /api/ingestao/precos montada UMA vez por ciclo do book (PriceBook.Ciclo) e por estado dos escudos
/// conhecidos (escudo novo publicado = outra resposta): a request so filtra a lista pronta e poe o ao vivo, sem copiar
/// o book. O ciclo cobre tudo que muda o preco ofertado: lote do feed, mercado fechando no inicio (VigiaRelogioPrecos) e
/// o fator global de odds (ReemitirPrecos).
/// </summary>
public sealed class PrecosPublicados
{
    private readonly PriceBook _book;
    private readonly PriceBookOddsPort _odds;
    private readonly EscudosConhecidos _escudos;
    private readonly object _trava = new();
    private volatile Retrato? _retrato;

    /// <summary>Um jogo publicado e as chaves para filtrar sem recalcular.</summary>
    public sealed record JogoPublicado(FixtureId Id, string Esporte, string LigaId, PrecosJogoResposta Resposta);

    private sealed record Retrato(long Ciclo, int Escudos, IReadOnlyList<JogoPublicado> Jogos);

    public PrecosPublicados(PriceBook book, PriceBookOddsPort odds, EscudosConhecidos escudos)
    {
        _book = book;
        _odds = odds;
        _escudos = escudos;
    }

    /// <summary>
    /// Quantas vezes a lista foi montada, e quantas A FRIO por uma leitura (request sem nenhuma lista pronta). Com o
    /// AquecimentoVitrine (startup + cada ciclo do feed), a frio e 0. A lista nunca sai de um ciclo velho: o preco
    /// servido tem de ser o vigente (fator global, mercado fechando); a leitura acha a do ciclo pronta ou espera o
    /// mesmo calculo, que ja esta rodando.
    /// </summary>
    public long Montagens { get; private set; }
    public long MontagensAFrio { get; private set; }

    /// <summary>Monta agora se o ciclo (ou os escudos) mudou (pre-aquecimento).</summary>
    public void Aquecer() => Montar(leitura: false);

    /// <summary>Os jogos nao encerrados, por inicio, prontos para responder.</summary>
    public IReadOnlyList<JogoPublicado> Jogos() => Montar(leitura: true);

    private IReadOnlyList<JogoPublicado> Montar(bool leitura)
    {
        var r = _retrato;
        if (r is not null && r.Ciclo == _book.Ciclo && r.Escudos == _escudos.Positivos) return r.Jogos;
        lock (_trava)
        {
            var ciclo = _book.Ciclo;
            var escudos = _escudos.Positivos;
            r = _retrato;
            if (r is not null && r.Ciclo == ciclo && r.Escudos == escudos) return r.Jogos;
            var jogos = _book.Listar()
                // Jogo encerrado ou abandonado nao e vitrine: sai da lista. (Os bilhetes guardam os nomes no aceite.)
                .Where(j => j.Jogo.Status is not (FixtureStatus.Finished or FixtureStatus.Abandoned))
                .Select(j => new JogoPublicado(j.Jogo.Id, Esportes.DoJogo(j.Jogo), Vitrine.CatalogoVitrine.LigaId(j.Jogo), Montar(j)))
                .ToList();
            _retrato = new Retrato(ciclo, escudos, jogos);
            if (leitura && r is null) MontagensAFrio++;
            Montagens++;
            return jogos;
        }
    }

    private PrecosJogoResposta Montar(JogoNoBook j) => new(
        j.Jogo.Id.Value,
        j.Jogo.Mandante,
        j.Jogo.Visitante,
        j.Jogo.Inicio,
        j.Jogo.Status.ToString(),
        j.Mercados.Select(m => new PrecosMercadoResposta(
            m.Mercado.Id.Value,
            m.Mercado.Nome,
            m.Aberto,
            m.Selecoes.Select(s =>
            {
                var p = _odds.Ofertar(s.Preco);
                return new PrecosSelecaoResposta(s.Selecao.Id.Value, s.Selecao.Rotulo, p?.Odd, p?.Estado.ToString(), p?.Version);
            }).ToList(),
            m.Mercado.AoVivo)).ToList(),
        j.Jogo.Liga,
        j.Jogo.Pais,
        j.Jogo.Rodada,
        // So escudo CONHECIDO vai para o front (sem 404 no navegador); desconhecido = brasao de iniciais.
        _escudos.Publicavel(j.Jogo.LigaLogoUrl),
        _escudos.Publicavel(j.Jogo.MandanteLogoUrl),
        _escudos.Publicavel(j.Jogo.VisitanteLogoUrl),
        j.Jogo.Estadio,
        j.Jogo.Cidade,
        j.Jogo.Arbitro,
        j.Jogo.ArbitroPais,
        Esportes.DoJogo(j.Jogo),
        null,
        Esportes.SportKey(j.Jogo));
}
