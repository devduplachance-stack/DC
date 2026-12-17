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
/// <item>futebol: intervalo = periods.p1 (gols do 1o tempo), se coerente com o final; liquida os mercados de tempo.</item>
/// <item>basquete/futebol americano: o Vencedor e os totais incluem a prorrogacao -> placar de cabeca (home/away;
/// nunca penaltis), senao ot, senao ft.</item>
/// <item>tenis: SETS = periods.ft (set sports: sets vencidos), senao o placar de cabeca; GAMES = soma de p1..pN
/// (games de cada set). Partida COMPLETA: alguem chegou aos sets necessarios (melhor de 3; Grand Slam melhor de 5),
/// um pN por set e todo pN e set fechado -> Encerrado.
/// Partida INCOMPLETA com status settled = desistencia/W.O. (a doc nao tem campo "retired": o sinal real e o
/// settled com placar que nao fecha a partida) -> Desistencia, regra ja existente: games/sets/handicaps devolvidos,
/// Vencedor para quem avanca. Quem avanca: so quando o proprio feed diz, isto e, o ft/placar de sets credita a
/// partida a um jogador (chegou aos sets necessarios) mesmo com o ultimo set aberto. Sem isso, o Vencedor vai ao
/// gerente (AguardandoManual). Sets da Desistencia = so os sets FECHADOS (0 sets fechados = tudo devolvido).
/// Placar incoerente (set do meio aberto, sets que nao batem com os pN) -> null (gerente).</item>
/// </list>
/// </summary>
public static class ResultadoOddsApiIo
{
    public static JogoEncerrado? Encerramento(FixtureId jogo, string esporte, string? status, OiPlacar? scores, DateTimeOffset em,
        int melhorDe = 3)
    {
        var st = status?.Trim().ToLowerInvariant();
        if (st == "cancelled")
            return new JogoEncerrado(jogo, 0, 0, StatusEncerramento.Cancelado, EncerradoEm: em);
        if (st != "settled" || scores is null)
            return null;

        if (esporte == Esportes.Tenis)
            return Tenis(jogo, scores, em, melhorDe);

        (int Casa, int Fora)? placar;
        if (Esportes.SemEmpate(esporte))
            placar = scores.Home is { } h && scores.Away is { } a ? (h, a) : scores.Periodo("ot") ?? scores.Periodo("ft");
        else
            placar = scores.Periodo("ft")
                     ?? (scores.Periodo("ot") is null && scores.Periodo("ap") is null && scores.Home is { } h && scores.Away is { } a
                         ? (h, a) : null);

        if (placar is not { } p) return null;
        // Futebol: intervalo = periods.p1 (1o tempo), so se coerente com o final (cada lado entre 0 e o final): liquida os
        // mercados de tempo pelo placar de cada periodo. Sem p1 (ou incoerente), os de tempo vao ao grade/gerente.
        var intervalo = esporte == Esportes.Futebol && scores.Periodo("p1") is { } p1
                        && PlacarTempos.De(p.Casa, p.Fora, p1.Casa, p1.Fora) is not null
            ? p1 : ((int Casa, int Fora)?)null;
        return new JogoEncerrado(jogo, p.Casa, p.Fora, StatusEncerramento.Encerrado, EncerradoEm: em,
            IntervaloCasa: intervalo?.Casa, IntervaloFora: intervalo?.Fora);
    }

    /// <summary>Melhor de quantos sets: Grand Slam masculino = 5 (pelo sport_key do catalogo), o resto 3.</summary>
    public static int MelhorDe(string? competicao)
    {
        var c = (competicao ?? "").ToLowerInvariant();
        return c.Contains("australian_open") || c.Contains("french_open") || c.Contains("roland_garros")
               || c.Contains("wimbledon") || c.Contains("us_open") ? 5 : 3;
    }

    /// <summary>Set fechado: 6+ games com 2 de vantagem, ou 7-6 (tie-break; tambem o super tie-break do set final).</summary>
    public static bool SetFechado(int a, int b)
    {
        int max = Math.Max(a, b), min = Math.Min(a, b);
        return (max >= 6 && max - min >= 2) || (max == 7 && min == 6);
    }

    private static JogoEncerrado? Tenis(FixtureId jogo, OiPlacar scores, DateTimeOffset em, int melhorDe)
    {
        var sets = scores.Periodo("ft") ?? (scores.Home is { } h && scores.Away is { } a ? (h, a) : null);
        if (sets is not { } s) return null; // settled sem resultado (home/away null): gerente
        var porSet = scores.PeriodosNumerados();
        var precisa = melhorDe / 2 + 1;
        int gamesCasa = porSet.Sum(p => p.Casa), gamesFora = porSet.Sum(p => p.Fora);

        // Sets fechados, em ordem; so o ULTIMO pN pode estar aberto.
        int fc = 0, ff = 0;
        for (var i = 0; i < porSet.Count; i++)
        {
            var (c, f) = porSet[i];
            if (SetFechado(c, f)) { if (c > f) fc++; else ff++; }
            else if (i < porSet.Count - 1) return null; // set do meio aberto: placar incoerente
        }
        var ultimoAberto = porSet.Count > 0 && !SetFechado(porSet[^1].Casa, porSet[^1].Fora);

        // Completa: vencedor nos sets, todo set fechado e batendo com os pN.
        if (!ultimoAberto && Math.Max(s.Casa, s.Fora) == precisa && s.Casa != s.Fora && (fc, ff) == (s.Casa, s.Fora))
            return new JogoEncerrado(jogo, gamesCasa, gamesFora, StatusEncerramento.Encerrado,
                EncerradoEm: em, SetsCasa: s.Casa, SetsFora: s.Fora);

        // Incompleta (desistencia/W.O.). Quem avanca: o placar de sets do feed credita a partida a alguem.
        string? avanca = null;
        if (Math.Max(s.Casa, s.Fora) >= precisa && s.Casa != s.Fora)
        {
            if (s.Casa < fc || s.Fora < ff) return null; // o feed da menos sets que os pN mostram: incoerente
            avanca = s.Casa > s.Fora ? "casa" : "fora";
        }
        else if ((s.Casa, s.Fora) != (fc, ff))
        {
            return null; // sets que nao batem com os pN: gerente
        }
        if (Math.Max(fc, ff) >= precisa) return null; // pN mostram partida decidida mas nao bateu acima: incoerente

        return new JogoEncerrado(jogo, gamesCasa, gamesFora, StatusEncerramento.Desistencia,
            EncerradoEm: em, SetsCasa: fc, SetsFora: ff, VencedorDesistencia: avanca);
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
