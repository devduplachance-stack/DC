using System.Globalization;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Orquestrador;

/// <summary>
/// Placar final: gols no futebol, pontos nos esportes sem empate, GAMES no tenis. Sets so no tenis (quem
/// vence a partida); null nos outros. Intervalo: gols do 1o tempo no futebol (mercados de tempo), se a fonte informou.
/// </summary>
public readonly record struct PlacarFinal(int Casa, int Fora, int? SetsCasa = null, int? SetsFora = null,
    int? IntervaloCasa = null, int? IntervaloFora = null)
{
    public int Total => Casa + Fora;

    /// <summary>Futebol: placar por periodo (intervalo + final), quando o intervalo veio e e coerente; senao null.</summary>
    public PlacarTempos? Tempos => PlacarTempos.De(Casa, Fora, IntervaloCasa, IntervaloFora);
    public override string ToString() => $"{Casa}-{Fora}";
}

/// <summary>
/// Resultado de uma selecao. FatorDevolucao: fracao do stake devolvida (push). FracaoGanha: fracao do stake
/// que ganhou (paga a odd). Linha de quarto liquida em duas metades: MeioGanha = metade ganha + metade
/// devolvida; MeioPerdida = metade devolvida + metade perdida.
/// </summary>
public sealed record ResultadoSelecao(SettlementResult Resultado, decimal FatorDevolucao)
{
    public static readonly ResultadoSelecao Ganha = new(SettlementResult.Won, 0m);
    public static readonly ResultadoSelecao Perdida = new(SettlementResult.Lost, 0m);
    public static readonly ResultadoSelecao Devolvida = new(SettlementResult.Void, 1m);
    public static readonly ResultadoSelecao MeioGanha = new(SettlementResult.HalfWon, 0.5m);
    public static readonly ResultadoSelecao MeioPerdida = new(SettlementResult.HalfLost, 0.5m);

    public static ResultadoSelecao De(bool ganhou) => ganhou ? Ganha : Perdida;

    /// <summary>Do SettlementResult (rota manual): Won, Lost, Void, HalfWon ou HalfLost.</summary>
    public static ResultadoSelecao? De(SettlementResult r) => r switch
    {
        SettlementResult.Won => Ganha,
        SettlementResult.Lost => Perdida,
        SettlementResult.Void => Devolvida,
        SettlementResult.HalfWon => MeioGanha,
        SettlementResult.HalfLost => MeioPerdida,
        _ => null,
    };

    public decimal FracaoGanha => Resultado switch
    {
        SettlementResult.Won => 1m,
        SettlementResult.HalfWon => 0.5m,
        _ => 0m,
    };

    /// <summary>
    /// Quanto a perna multiplica no retorno: fracao ganha x odd + fracao devolvida. Ganha = odd, Perdida = 0,
    /// Devolvida = 1, MeioGanha = (odd + 1) / 2, MeioPerdida = 1/2.
    /// </summary>
    public decimal Multiplicador(decimal odd) => Resultado == SettlementResult.Pending
        ? throw new InvalidOperationException("Selecao ainda nao apurada nao entra no retorno.")
        : FracaoGanha * odd + FatorDevolucao;

    /// <summary>
    /// Junta as duas metades de uma linha de quarto (cada uma Ganha, Devolvida ou Perdida). As meias-linhas
    /// vizinhas ficam a 0,5 uma da outra, entao "ganha + perde" nao acontece.
    /// </summary>
    public static ResultadoSelecao Metades(ResultadoSelecao a, ResultadoSelecao b)
    {
        var (ganhas, devolvidas) = (
            (a == Ganha ? 1 : 0) + (b == Ganha ? 1 : 0),
            (a == Devolvida ? 1 : 0) + (b == Devolvida ? 1 : 0));
        return (ganhas, devolvidas) switch
        {
            (2, 0) => Ganha,
            (1, 1) => MeioGanha,
            (0, 2) => Devolvida,
            (0, 1) => MeioPerdida,
            (0, 0) => Perdida,
            _ => throw new InvalidOperationException($"Metades incompativeis: {a.Resultado} e {b.Resultado}."),
        };
    }
}

/// <summary>
/// Avalia uma familia de mercados. Tipo e opcao sao os dos ids da casa: mercado "{jogo}:{tipo}" e
/// selecao "{mercado}:{opcao}" (mesma convencao no simulado, The Odds API e API-Football).
/// Devolve null quando nao atende o tipo/opcao (o proximo avaliador tenta). Para plugar um esporte
/// novo (ex.: tenis por games/sets), registre outro IAvaliadorMercado: nada aqui muda.
/// </summary>
public interface IAvaliadorMercado
{
    ResultadoSelecao? Avaliar(string tipo, string opcao, PlacarFinal placar);
}

/// <summary>
/// Liquidacao pelo placar final. Funcoes puras: mesmo placar, mesmo resultado. Mercado ou opcao que
/// nenhum avaliador conhece: ForaDeEscopo = true e NAO ha resultado (quem chama segura a selecao para a
/// liquidacao manual; nada de devolver calado). O Resultado devolvido nesse caso e so um marcador.
/// </summary>
public sealed class AvaliadorMercado
{
    private readonly IReadOnlyList<IAvaliadorMercado> _avaliadores;

    public AvaliadorMercado(IEnumerable<IAvaliadorMercado>? extras = null)
        => _avaliadores = [.. extras ?? [], new AvaliadorTenis(), new AvaliadorTempos(), new AvaliadorPorPlacar()];

    public static AvaliadorMercado Padrao { get; } = new();

    public (ResultadoSelecao Resultado, bool ForaDeEscopo) Avaliar(string tipo, string opcao, PlacarFinal placar)
    {
        foreach (var a in _avaliadores)
            if (a.Avaliar(tipo, opcao, placar) is { } r)
                return (r, false);
        return (ResultadoSelecao.Devolvida, true);
    }

    /// <summary>Linha do mercado pelo tipo (total_gols_2.5 -> 2.5, handicap_-0.75 -> -0.75); senao null.</summary>
    public static decimal? LinhaDoTipo(string tipo)
    {
        foreach (var prefixo in AvaliadorPorPlacar.PrefixosComLinha)
            if (tipo.StartsWith(prefixo, StringComparison.Ordinal))
                return AvaliadorPorPlacar.Linha(tipo[prefixo.Length..]);
        return null;
    }

    /// <summary>Tipo e opcao a partir dos ids gravados no bilhete (prefixo do jogo e do mercado).</summary>
    public static (string Tipo, string Opcao) TipoEOpcao(string jogoId, string mercadoId, string selecaoId)
    {
        var tipo = mercadoId.StartsWith(jogoId + ":", StringComparison.Ordinal) ? mercadoId[(jogoId.Length + 1)..] : mercadoId;
        var opcao = selecaoId.StartsWith(mercadoId + ":", StringComparison.Ordinal) ? selecaoId[(mercadoId.Length + 1)..] : selecaoId;
        return (tipo, opcao);
    }
}

/// <summary>
/// Mercados decididos so pelo placar final, em gols ou pontos (a regra e a mesma):
/// 1x2, dupla_chance, ambas_marcam, total_gols_{L} / total_pontos_{L}, handicap_{L do mandante},
/// faixa_gols, placar_exato ("{casa}-{fora}" ou "outro"), vencedor (2 vias, sem empate) e os derivados de gols de
/// ModeloGols.DesfechoMercado (empate_anula, total_casa_/total_fora_, sem_sofrer_*, par_impar, gols_exatos,
/// margem_vitoria, times_marcam, hcp_europeu_). primeiro_marcar/ultimo_marcar: so quando o placar decide (0-0 ou um
/// time so marcou); com os dois marcando, fora de escopo -> liquidacao externa (grade) ou gerente.
/// Totais e handicaps aceitam linha inteira, meia (.5) e de quarto (.25/.75): a de quarto divide o stake
/// nas duas meias-linhas vizinhas (-0.75 = -0.5 e -1.0; 2.25 = 2.0 e 2.5) e soma as metades.
/// </summary>
public sealed class AvaliadorPorPlacar : IAvaliadorMercado
{
    // Os mais longos primeiro: "handicap_games_-1.5" tambem comeca com "handicap_".
    internal static readonly string[] PrefixosComLinha =
        ["total_gols_", "total_pontos_", AvaliadorTenis.PrefixoTotal, AvaliadorTenis.PrefixoHandicap, "handicap_",
         "total_casa_", "total_fora_", "hcp_europeu_", "primeiro_tempo_total_", "segundo_tempo_total_"];

    public ResultadoSelecao? Avaliar(string tipo, string opcao, PlacarFinal p)
    {
        if (tipo.StartsWith("total_gols_", StringComparison.Ordinal))
            return Total(Linha(tipo["total_gols_".Length..]), opcao, p);
        if (tipo.StartsWith("total_pontos_", StringComparison.Ordinal))
            return Total(Linha(tipo["total_pontos_".Length..]), opcao, p);
        if (tipo.StartsWith("handicap_", StringComparison.Ordinal))
            return Handicap(Linha(tipo["handicap_".Length..]), opcao, p);

        return (tipo, opcao) switch
        {
            ("1x2", "casa") => ResultadoSelecao.De(p.Casa > p.Fora),
            ("1x2", "empate") => ResultadoSelecao.De(p.Casa == p.Fora),
            ("1x2", "fora") => ResultadoSelecao.De(p.Fora > p.Casa),

            ("dupla_chance", "1x") => ResultadoSelecao.De(p.Casa >= p.Fora),
            ("dupla_chance", "12") => ResultadoSelecao.De(p.Casa != p.Fora),
            ("dupla_chance", "x2") => ResultadoSelecao.De(p.Fora >= p.Casa),

            ("ambas_marcam", "sim") => ResultadoSelecao.De(p.Casa > 0 && p.Fora > 0),
            ("ambas_marcam", "nao") => ResultadoSelecao.De(p.Casa == 0 || p.Fora == 0),

            ("faixa_gols", "0-1") => ResultadoSelecao.De(p.Total <= 1),
            ("faixa_gols", "2-3") => ResultadoSelecao.De(p.Total is 2 or 3),
            ("faixa_gols", "4+") => ResultadoSelecao.De(p.Total >= 4),

            // Sem empate (NBA/NFL): o placar final ja inclui prorrogacao. Empate mesmo assim (NFL) = devolvida.
            ("vencedor", "casa") => p.Casa == p.Fora ? ResultadoSelecao.Devolvida : ResultadoSelecao.De(p.Casa > p.Fora),
            ("vencedor", "fora") => p.Casa == p.Fora ? ResultadoSelecao.Devolvida : ResultadoSelecao.De(p.Fora > p.Casa),

            ("placar_exato", _) => PlacarExato(opcao, p) ?? De(ModeloGols.DesfechoMercado(tipo, opcao, p.Casa, p.Fora)),
            ("primeiro_marcar" or "ultimo_marcar", _) => De(ModeloGols.DesfechoPrimeiroUltimo(opcao, p.Casa, p.Fora)),
            // Mercados de gols derivados (empate anula, total do time, sem sofrer gol, par/impar, gols exatos, margem,
            // quais times marcam, handicap europeu, placar "outro"): a MESMA funcao que os precifica pelo modelo.
            _ => De(ModeloGols.DesfechoMercado(tipo, opcao, p.Casa, p.Fora)),
        };
    }

    /// <summary>Desfecho do modelo -> resultado; null (nao decidivel pelo placar) segue null.</summary>
    private static ResultadoSelecao? De(DesfechoPerna? d) => d switch
    {
        DesfechoPerna.Ganha => ResultadoSelecao.Ganha,
        DesfechoPerna.Perde => ResultadoSelecao.Perdida,
        DesfechoPerna.Devolve => ResultadoSelecao.Devolvida,
        _ => null,
    };

    /// <summary>Linha invariante ("2.5", "-1.5", "+1.0", "220.5", "-0.75"); null se nao for numero.</summary>
    internal static decimal? Linha(string texto)
        => decimal.TryParse(texto, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var l)
            ? l
            : null;

    /// <summary>Linha em passos de 0,25 (inteira, .5 ou quarto). Outra coisa (ex.: 2.1) fica fora.</summary>
    private static bool LinhaSuportada(decimal linha) => linha * 4 == decimal.Truncate(linha * 4);

    private static bool Quarto(decimal linha) => linha * 2 != decimal.Truncate(linha * 2);

    /// <summary>Compara a margem com zero: positiva ganha, zero devolve (push), negativa perde.</summary>
    private static ResultadoSelecao PorMargem(decimal margem)
        => margem > 0 ? ResultadoSelecao.Ganha : margem == 0 ? ResultadoSelecao.Devolvida : ResultadoSelecao.Perdida;

    /// <summary>
    /// Liquida pela margem em funcao da linha. Linha de quarto: metade em linha - 0,25 e metade em
    /// linha + 0,25, cada uma pela propria margem, e junta (ResultadoSelecao.Metades).
    /// </summary>
    private static ResultadoSelecao PorLinha(decimal linha, Func<decimal, decimal> margem)
        => Quarto(linha)
            ? ResultadoSelecao.Metades(PorMargem(margem(linha - 0.25m)), PorMargem(margem(linha + 0.25m)))
            : PorMargem(margem(linha));

    /// <summary>Mais/menos: total contra a linha. Inteira igual ao total = push; .5 nunca empata; quarto divide.</summary>
    internal static ResultadoSelecao? Total(decimal? linha, string opcao, PlacarFinal p)
    {
        if (linha is not { } l || !LinhaSuportada(l))
            return null;
        return opcao switch
        {
            "mais" => PorLinha(l, x => p.Total - x),
            "menos" => PorLinha(l, x => x - p.Total),
            _ => null,
        };
    }

    /// <summary>
    /// Handicap: a linha do tipo e a do mandante; o visitante tem a oposta. Soma a linha ao placar do
    /// mandante e compara. Inteira pode dar push; .5 nao; quarto divide (-0.75 = -0.5 e -1.0).
    /// </summary>
    internal static ResultadoSelecao? Handicap(decimal? linha, string opcao, PlacarFinal p)
    {
        if (linha is not { } l || !LinhaSuportada(l))
            return null;
        return opcao switch
        {
            "casa" => PorLinha(l, x => p.Casa + x - p.Fora),
            // Visitante com a linha oposta (-l): margem dele = fora - l - casa. As metades sao as mesmas.
            "fora" => PorLinha(-l, x => p.Fora + x - p.Casa),
            _ => null,
        };
    }

    private static ResultadoSelecao? PlacarExato(string opcao, PlacarFinal p)
    {
        var partes = opcao.Split('-');
        return partes.Length == 2
               && int.TryParse(partes[0], NumberStyles.None, CultureInfo.InvariantCulture, out var c)
               && int.TryParse(partes[1], NumberStyles.None, CultureInfo.InvariantCulture, out var f)
            ? ResultadoSelecao.De(c == p.Casa && f == p.Fora)
            : null;
    }
}

/// <summary>
/// Tenis (ATP), pelo placar em GAMES e sets do JogoEncerrado:
/// <list type="bullet">
/// <item>vencedor_partida (casa/fora): quem venceu mais SETS. Sem sets no placar (fonte que so manda os
/// games) nao liquida: null -> aguardando liquidacao manual, porque o vencedor nao sai dos games;</item>
/// <item>total_games_{L} (mais/menos): total de games contra a linha, com push e linha de quarto;</item>
/// <item>handicap_games_{L do mandante} (casa/fora): games do mandante + linha contra os do visitante.</item>
/// </list>
/// Sem empate: tenis nao tem Dupla chance nem 1x2.
/// </summary>
public sealed class AvaliadorTenis : IAvaliadorMercado
{
    public const string TipoVencedor = "vencedor_partida";
    public const string PrefixoTotal = "total_games_";
    public const string PrefixoHandicap = "handicap_games_";

    /// <summary>
    /// Desistencia/W.O. no tenis (StatusEncerramento.Desistencia). Vencedor: para quem avanca, desde que ao
    /// menos 1 set tenha sido completado; sem set completo, devolvido. Total/Handicap de games (e qualquer
    /// outro mercado): devolvidos, a partida nao completou a duracao natural. Null = Vencedor sem o lado
    /// que avanca (dado incompleto): fica para a liquidacao manual.
    /// </summary>
    public static ResultadoSelecao? AvaliarDesistencia(string tipo, string opcao, int? setsCasa, int? setsFora, string? avanca)
    {
        if (tipo != TipoVencedor)
            return ResultadoSelecao.Devolvida;
        if ((setsCasa ?? 0) + (setsFora ?? 0) < 1)
            return ResultadoSelecao.Devolvida;
        if (avanca is not ("casa" or "fora") || opcao is not ("casa" or "fora"))
            return null;
        return ResultadoSelecao.De(opcao == avanca);
    }

    public ResultadoSelecao? Avaliar(string tipo, string opcao, PlacarFinal p)
    {
        if (tipo.StartsWith(PrefixoTotal, StringComparison.Ordinal))
            return AvaliadorPorPlacar.Total(AvaliadorPorPlacar.Linha(tipo[PrefixoTotal.Length..]), opcao, p);
        if (tipo.StartsWith(PrefixoHandicap, StringComparison.Ordinal))
            return AvaliadorPorPlacar.Handicap(AvaliadorPorPlacar.Linha(tipo[PrefixoHandicap.Length..]), opcao, p);
        if (tipo != TipoVencedor || p.SetsCasa is not { } sc || p.SetsFora is not { } sf || sc == sf)
            return null;
        return opcao switch
        {
            "casa" => ResultadoSelecao.De(sc > sf),
            "fora" => ResultadoSelecao.De(sf > sc),
            _ => null,
        };
    }
}

/// <summary>
/// Futebol, mercados de tempo pelo placar de cada periodo (intervalo + final; 2o tempo = final - intervalo), com a MESMA
/// funcao que os precifica (ModeloTempos.Desfecho): primeiro_tempo_*, segundo_tempo_*, tempos_*, intervalo_final. Com o
/// intervalo, o 1o/ultimo a marcar do jogo tambem decide quando o tempo do 1o (ou do ultimo) gol teve um time so marcando.
/// Sem intervalo no placar: null (o mercado de tempo segue para a liquidacao externa ou o gerente).
/// </summary>
public sealed class AvaliadorTempos : IAvaliadorMercado
{
    public ResultadoSelecao? Avaliar(string tipo, string opcao, PlacarFinal placar)
    {
        if (placar.Tempos is not { } t) return null;
        var d = tipo is "primeiro_marcar" or "ultimo_marcar"
            ? ModeloTempos.DesfechoPrimeiroUltimo(tipo, opcao, t)
            : ModeloTempos.Desfecho(tipo, opcao, t);
        return d switch
        {
            DesfechoPerna.Ganha => ResultadoSelecao.Ganha,
            DesfechoPerna.Perde => ResultadoSelecao.Perdida,
            DesfechoPerna.Devolve => ResultadoSelecao.Devolvida,
            _ => null,
        };
    }
}
