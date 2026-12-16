using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>
/// Placar real do odds-api.io (scores de /events e das mensagens status do WebSocket) -> JogoEncerrado da
/// liquidacao JA EXISTENTE. Funcao pura. Null = nao da para liquidar com seguranca (placar ausente ou
/// incompleto): quem chama loga e espera (a varredura tenta de novo; o gerente pode encerrar a mao).
/// <list type="bullet">
/// <item>cancelled -> Cancelado (toda selecao devolvida). Evento re-emitido (replacedBy) tambem e cancelled.</item>
/// <item>futebol: os mercados da casa sao de 90 minutos -> periods.ft (fim do tempo regulamentar). Sem ft, o
/// placar de cabeca so vale se nao houve prorrogacao/penaltis (sem ot/ap): ele inclui a prorrogacao.</item>
/// <item>basquete/futebol americano: o Vencedor e os totais incluem a prorrogacao -> placar de cabeca (home/away;
/// nunca penaltis), senao ot, senao ft.</item>
/// <item>tenis: SETS = periods.ft (set sports: sets vencidos), senao o placar de cabeca; GAMES = soma de p1..pN
/// (games de cada set). Exige um vencedor nos sets e um pN por set jogado; partida incompleta (desistencia/W.O.:
/// a doc diz que o grader a devolve "incomplete_score") fica para o gerente (rota de encerramento com Desistencia).</item>
/// </list>
/// </summary>
public static class ResultadoOddsApiIo
{
    public static JogoEncerrado? Encerramento(FixtureId jogo, string esporte, string? status, OiPlacar? scores, DateTimeOffset em)
    {
        var st = status?.Trim().ToLowerInvariant();
        if (st == "cancelled")
            return new JogoEncerrado(jogo, 0, 0, StatusEncerramento.Cancelado, EncerradoEm: em);
        if (st != "settled" || scores is null)
            return null;

        if (esporte == Esportes.Tenis)
        {
            var sets = scores.Periodo("ft") ?? (scores.Home is { } h && scores.Away is { } a ? (h, a) : null);
            var porSet = scores.PeriodosNumerados();
            if (sets is not { } s || s.Casa == s.Fora || porSet.Count != s.Casa + s.Fora)
                return null;
            return new JogoEncerrado(jogo, porSet.Sum(p => p.Casa), porSet.Sum(p => p.Fora), StatusEncerramento.Encerrado,
                EncerradoEm: em, SetsCasa: s.Casa, SetsFora: s.Fora);
        }

        (int Casa, int Fora)? placar;
        if (Esportes.SemEmpate(esporte))
            placar = scores.Home is { } h && scores.Away is { } a ? (h, a) : scores.Periodo("ot") ?? scores.Periodo("ft");
        else
            placar = scores.Periodo("ft")
                     ?? (scores.Periodo("ot") is null && scores.Periodo("ap") is null && scores.Home is { } h && scores.Away is { } a
                         ? (h, a) : null);

        return placar is { } p ? new JogoEncerrado(jogo, p.Casa, p.Fora, StatusEncerramento.Encerrado, EncerradoEm: em) : null;
    }
}

/// <summary>
/// Relogio da partida ao vivo: o servidor manda clock a cada ~30 s (e em cada score/status); entre eles, conta
/// para frente a partir de playedSeconds enquanto running=true, parado com running=false. O valor do servidor
/// sempre substitui o local.
/// </summary>
public sealed record RelogioPartida(int SegundosJogados, bool Rodando, DateTimeOffset RecebidoEm, int? Periodo, string? Detalhe)
{
    public static RelogioPartida? De(OiRelogio? c, DateTimeOffset agora)
        => c is null ? null
            : c.PlayedSeconds is { } s ? new RelogioPartida(s, c.Running == true, agora, c.Period, c.StatusDetail)
            : c.Minute is { } m ? new RelogioPartida(m * 60, c.Running == true, agora, c.Period, c.StatusDetail)
            : null;

    public int SegundosAgora(DateTimeOffset agora)
        => SegundosJogados + (Rodando ? Math.Max(0, (int)(agora - RecebidoEm).TotalSeconds) : 0);

    /// <summary>Minuto "de jogo" (1o minuto = 1), como o futebol mostra.</summary>
    public int MinutoAgora(DateTimeOffset agora) => SegundosAgora(agora) / 60 + 1;
}
