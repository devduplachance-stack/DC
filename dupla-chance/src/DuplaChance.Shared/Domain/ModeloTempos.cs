using System.Globalization;

namespace DuplaChance.Shared.Domain;

// ===== ADITIVO (mercados de tempo pelo modelo): divisao dos gols do ModeloGols em 1o e 2o tempo. Mesma funcao (Desfecho)
// precifica (somando a distribuicao do modelo) e liquida (placar do intervalo + placar final): consistencia por construcao.
// Sem I/O, sem relogio: so matematica. =====

/// <summary>
/// Placar por periodo de um jogo de futebol (90 minutos): intervalo (1o tempo) e final do tempo regulamentar. O 2o tempo e
/// a diferenca. Coerente quando 0 &lt;= intervalo &lt;= final em cada lado.
/// </summary>
public readonly record struct PlacarTempos(int IntervaloCasa, int IntervaloFora, int FinalCasa, int FinalFora)
{
    public int SegundoCasa => FinalCasa - IntervaloCasa;
    public int SegundoFora => FinalFora - IntervaloFora;

    public bool Coerente => IntervaloCasa >= 0 && IntervaloFora >= 0 && IntervaloCasa <= FinalCasa && IntervaloFora <= FinalFora;

    /// <summary>Placar por periodo a partir do intervalo e do final; null se faltar o intervalo ou nao for coerente.</summary>
    public static PlacarTempos? De(int finalCasa, int finalFora, int? intervaloCasa, int? intervaloFora)
        => intervaloCasa is { } ic && intervaloFora is { } @if && new PlacarTempos(ic, @if, finalCasa, finalFora) is { Coerente: true } p
            ? p : null;
}

/// <summary>
/// Modelo do jogo dividido em tempos: o Dixon-Coles do jogo inteiro e a fracao dos gols esperados no 1o tempo
/// (lambda do 1o tempo = f x lambda, do 2o = (1 - f) x lambda, para cada time). Cada tempo e um Dixon-Coles com o mesmo
/// rho (sempre valido: lambdas menores so alargam a faixa de rho) e os dois tempos sao independentes.
/// </summary>
public sealed record ParametrosModeloTempos(ParametrosModeloGols Jogo, double FracaoPrimeiroTempo)
{
    public ParametrosModeloGols PrimeiroTempo => Jogo with
    {
        LambdaCasa = Jogo.LambdaCasa * FracaoPrimeiroTempo,
        LambdaFora = Jogo.LambdaFora * FracaoPrimeiroTempo,
    };

    public ParametrosModeloGols SegundoTempo => Jogo with
    {
        LambdaCasa = Jogo.LambdaCasa * (1 - FracaoPrimeiroTempo),
        LambdaFora = Jogo.LambdaFora * (1 - FracaoPrimeiroTempo),
    };
}

/// <summary>Matrizes de placar de cada tempo (P(i x j) no 1o tempo e P(k x l) no 2o tempo).</summary>
public sealed record MatrizesTempos(ParametrosModeloTempos Parametros, double[,] PrimeiroTempo, double[,] SegundoTempo);

/// <summary>
/// Mercados de tempo do modelo de gols. Tipos (opcoes):
/// <list type="bullet">
/// <item>"primeiro_tempo_{mercado}" / "segundo_tempo_{mercado}": qualquer mercado de placar de
/// <see cref="ModeloGols.DesfechoMercado"/> aplicado ao placar DAQUELE tempo, com "total_{L}" no lugar de "total_gols_{L}":
/// total_{L} mais/menos, 1x2, dupla_chance, ambas_marcam, total_casa_{L}/total_fora_{L}, par_impar;</item>
/// <item>"primeiro_tempo_primeiro_marcar" casa/nenhum/fora: 1o time a marcar no 1o tempo (decide com 0-0 no intervalo ou
/// so um time marcando nele; os dois marcando: null, precisa da ordem dos gols);</item>
/// <item>"tempos_gol_em_ambos" sim/nao (mais de 0,5 gol em cada tempo); "tempos_casa_marca_ambos" /
/// "tempos_fora_marca_ambos" sim/nao (o time marca nos dois tempos); "tempos_menos_{L}_ambos" sim/nao (menos de L gols
/// em cada tempo); "tempos_mais_gols" primeiro/segundo/igual (tempo com mais gols);</item>
/// <item>"intervalo_final" "{intervalo}-{final}" com casa/empate/fora (ex.: "empate-casa").</item>
/// </list>
/// "primeiro_marcar"/"ultimo_marcar" do jogo inteiro tambem decidem mais vezes com o intervalo: ver
/// <see cref="DesfechoPrimeiroUltimo"/>.
/// </summary>
public static class ModeloTempos
{
    /// <summary>Fracao dos gols no 1o tempo sem linha de total do 1o tempo no feed (o historico das ligas fica perto de 45%).</summary>
    public const double FracaoPadrao = 0.45;

    /// <summary>Faixa aceita na calibracao (fora disso a linha do feed e tratada como ruido).</summary>
    public const double FracaoMinima = 0.30, FracaoMaxima = 0.60;

    public const string PrefixoPrimeiro = "primeiro_tempo_";
    public const string PrefixoSegundo = "segundo_tempo_";
    public const string PrefixoAmbos = "tempos_";
    public const string TipoPrimeiroMarcarPrimeiroTempo = "primeiro_tempo_primeiro_marcar";
    public const string TipoIntervaloFinal = "intervalo_final";

    public static MatrizesTempos Matrizes(ParametrosModeloTempos p)
        => new(p, ModeloGols.Matriz(p.PrimeiroTempo), ModeloGols.Matriz(p.SegundoTempo));

    /// <summary>Linha de total de gols do 1o tempo do feed: prob. justa de "mais" e peso.</summary>
    public sealed record LinhaTotalTempo(double Linha, double PMais, double Peso = 1.0);

    /// <summary>
    /// Fracao do 1o tempo que reproduz as linhas de total do 1o tempo (minimos quadrados ponderados, busca de secao aurea em
    /// [FracaoMinima, FracaoMaxima]); sem linha .5 valida: <see cref="FracaoPadrao"/>. Devolve a fracao e se calibrou.
    /// </summary>
    public static (double Fracao, bool Calibrou) CalibrarFracao(ParametrosModeloGols jogo, IReadOnlyList<LinhaTotalTempo> linhas)
    {
        var validas = linhas.Where(l => l.PMais is > 0 and < 1 && l.Peso > 0 && l.Linha > 0 && l.Linha * 2 % 2 == 1).ToList();
        if (validas.Count == 0) return (FracaoPadrao, false);

        double Erro(double f)
        {
            var m = ModeloGols.Matriz(new ParametrosModeloTempos(jogo, f).PrimeiroTempo);
            return validas.Sum(l => l.Peso * Math.Pow(ModeloGols.Mais(m, l.Linha) - l.PMais, 2));
        }

        // Secao aurea: P(mais) no 1o tempo cresce com f, entao o erro e unimodal na faixa.
        double a = FracaoMinima, b = FracaoMaxima;
        var phi = (Math.Sqrt(5) - 1) / 2;
        double c = b - phi * (b - a), d = a + phi * (b - a), ec = Erro(c), ed = Erro(d);
        for (var i = 0; i < 60 && b - a > 1e-7; i++)
        {
            if (ec < ed) { b = d; d = c; ed = ec; c = b - phi * (b - a); ec = Erro(c); }
            else { a = c; c = d; ec = ed; d = a + phi * (b - a); ed = Erro(d); }
        }
        return ((a + b) / 2, true);
    }

    /// <summary>
    /// Desfecho de uma selecao de tempo pelo placar por periodo. Null = tipo/opcao fora deste escopo ou nao decidivel
    /// pelos placares (ex.: 1o a marcar no 1o tempo com os dois marcando nele).
    /// </summary>
    public static DesfechoPerna? Desfecho(string tipo, string opcao, PlacarTempos p)
    {
        if (tipo == TipoPrimeiroMarcarPrimeiroTempo)
            return ModeloGols.DesfechoPrimeiroUltimo(opcao, p.IntervaloCasa, p.IntervaloFora);
        if (tipo == TipoIntervaloFinal)
            return IntervaloFinal(opcao, p);
        if (tipo.StartsWith(PrefixoPrimeiro, StringComparison.Ordinal))
            return DoTempo(tipo[PrefixoPrimeiro.Length..], opcao, p.IntervaloCasa, p.IntervaloFora);
        if (tipo.StartsWith(PrefixoSegundo, StringComparison.Ordinal))
            return DoTempo(tipo[PrefixoSegundo.Length..], opcao, p.SegundoCasa, p.SegundoFora);
        if (!tipo.StartsWith(PrefixoAmbos, StringComparison.Ordinal))
            return null;

        int t1 = p.IntervaloCasa + p.IntervaloFora, t2 = p.SegundoCasa + p.SegundoFora;
        var resto = tipo[PrefixoAmbos.Length..];
        bool? sim = resto switch
        {
            "gol_em_ambos" => t1 > 0 && t2 > 0,
            "casa_marca_ambos" => p.IntervaloCasa > 0 && p.SegundoCasa > 0,
            "fora_marca_ambos" => p.IntervaloFora > 0 && p.SegundoFora > 0,
            _ when resto.StartsWith("menos_", StringComparison.Ordinal) && resto.EndsWith("_ambos", StringComparison.Ordinal)
                   && LinhaMeia(resto["menos_".Length..^"_ambos".Length]) is { } l => t1 < l && t2 < l,
            _ => null,
        };
        if (sim is { } s)
            return opcao switch { "sim" => De(s), "nao" => De(!s), _ => null };
        if (resto == "mais_gols")
            return opcao switch { "primeiro" => De(t1 > t2), "segundo" => De(t2 > t1), "igual" => De(t1 == t2), _ => null };
        return null;
    }

    /// <summary>A selecao e de tempo e decidivel por algum placar por periodo (tipo e opcao validos)?</summary>
    public static bool Coberta(string tipo, string opcao) => Desfecho(tipo, opcao, new PlacarTempos(0, 0, 0, 0)) is not null;

    /// <summary>
    /// Probabilidade JUSTA efetiva pelo modelo: P(ganha) / (1 - P(devolve)), somando a distribuicao dos dois tempos (cada
    /// tempo sozinho quando o mercado so depende dele). 1o a marcar no 1o tempo: pelas taxas de marcacao (P(0-0 no 1o tempo)
    /// para "nenhum" e lambda_casa / (lambda_casa + lambda_fora) para quem marca primeiro). Null se nao coberta.
    /// </summary>
    public static double? Probabilidade(MatrizesTempos m, string tipo, string opcao)
    {
        if (!Coberta(tipo, opcao)) return null;
        var n = ModeloGols.MaxGols;
        if (tipo == TipoPrimeiroMarcarPrimeiroTempo)
        {
            var (pc, pn, pf) = ModeloGols.PrimeiroAMarcar(m.PrimeiroTempo, m.Parametros.PrimeiroTempo);
            return opcao switch { "casa" => pc, "nenhum" => pn, _ => pf };
        }

        double ganha = 0, devolve = 0;
        void Somar(DesfechoPerna? d, double peso)
        {
            if (d == DesfechoPerna.Ganha) ganha += peso;
            else if (d == DesfechoPerna.Devolve) devolve += peso;
        }

        if (tipo.StartsWith(PrefixoPrimeiro, StringComparison.Ordinal) || tipo.StartsWith(PrefixoSegundo, StringComparison.Ordinal))
        {
            var primeiro = tipo.StartsWith(PrefixoPrimeiro, StringComparison.Ordinal);
            var mt = primeiro ? m.PrimeiroTempo : m.SegundoTempo;
            for (var i = 0; i <= n; i++)
                for (var j = 0; j <= n; j++)
                    Somar(Desfecho(tipo, opcao, primeiro ? new PlacarTempos(i, j, i, j) : new PlacarTempos(0, 0, i, j)), mt[i, j]);
        }
        else
        {
            // So as celulas com massa (o resto, abaixo de 1e-12 por tempo, nao muda nada na 6a casa).
            var h1 = Celulas(m.PrimeiroTempo);
            var h2 = Celulas(m.SegundoTempo);
            foreach (var (i, j, p1) in h1)
                foreach (var (k, l, p2) in h2)
                    Somar(Desfecho(tipo, opcao, new PlacarTempos(i, j, i + k, j + l)), p1 * p2);
        }
        return devolve >= 1 ? 0 : ganha / (1 - devolve);
    }

    private static List<(int I, int J, double P)> Celulas(double[,] m)
    {
        var r = new List<(int, int, double)>();
        for (var i = 0; i <= ModeloGols.MaxGols; i++)
            for (var j = 0; j <= ModeloGols.MaxGols; j++)
                if (m[i, j] >= 1e-12) r.Add((i, j, m[i, j]));
        return r;
    }

    /// <summary>
    /// 1o/ultimo time a marcar no jogo ("primeiro_marcar"/"ultimo_marcar" casa/nenhum/fora) com o placar por periodo: decide
    /// quando o periodo do 1o (ou do ultimo) gol teve um time so marcando. Ex.: intervalo 1-0 e final 1-2 = o mandante marcou
    /// primeiro e o visitante por ultimo. Os dois marcando no mesmo tempo decisivo: null (ordem dos gols).
    /// </summary>
    public static DesfechoPerna? DesfechoPrimeiroUltimo(string tipo, string opcao, PlacarTempos p)
    {
        if (opcao is not ("casa" or "nenhum" or "fora") || tipo is not ("primeiro_marcar" or "ultimo_marcar")) return null;
        (int Casa, int Fora) h1 = (p.IntervaloCasa, p.IntervaloFora), h2 = (p.SegundoCasa, p.SegundoFora);
        var (antes, depois) = tipo == "primeiro_marcar" ? (h1, h2) : (h2, h1);
        var decisivo = antes.Casa + antes.Fora > 0 ? antes : depois;
        return ModeloGols.DesfechoPrimeiroUltimo(opcao, decisivo.Casa, decisivo.Fora);
    }

    private static DesfechoPerna? DoTempo(string resto, string opcao, int casa, int fora)
    {
        if (resto is "primeiro_marcar" or "ultimo_marcar") return null; // so o 1o tempo tem 1o a marcar (tipo proprio, acima)
        if (resto.StartsWith("total_", StringComparison.Ordinal) && !resto.StartsWith("total_casa_", StringComparison.Ordinal)
            && !resto.StartsWith("total_fora_", StringComparison.Ordinal))
            resto = "total_gols_" + resto["total_".Length..];
        return ModeloGols.DesfechoMercado(resto, opcao, casa, fora);
    }

    private static DesfechoPerna? IntervaloFinal(string opcao, PlacarTempos p)
    {
        var partes = opcao.Split('-');
        if (partes.Length != 2 || Lado(partes[0]) is not { } ht || Lado(partes[1]) is not { } ft) return null;
        return De(Math.Sign(p.IntervaloCasa - p.IntervaloFora) == ht && Math.Sign(p.FinalCasa - p.FinalFora) == ft);
    }

    private static int? Lado(string s) => s switch { "casa" => 1, "empate" => 0, "fora" => -1, _ => null };

    private static DesfechoPerna De(bool ganha) => ganha ? DesfechoPerna.Ganha : DesfechoPerna.Perde;

    private static double? LinhaMeia(string texto)
        => decimal.TryParse(texto, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var l)
           && l > 0 && l * 2 == decimal.Truncate(l * 2) && l != decimal.Truncate(l)
            ? (double)l : null;
}
