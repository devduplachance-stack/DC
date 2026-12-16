using System.Globalization;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>
/// ILiquidacaoExternaPort pelo POST /settlements/grade do odds-api.io. Atende SO a cauda longa dos jogos "oi-":
/// escanteios_*, cartoes_* (e prop_* com Feed:OddsApiIo:Props), mercados de tempo (primeiro_tempo_*, segundo_tempo_*,
/// intervalo_final) e 1o/ultimo a marcar quando os dois times marcaram. Mercados de placar (1x2, dupla_chance,
/// ambas_marcam, total_*, handicap_*, vencedor*) NUNCA saem daqui: seguem no motor interno.
///
/// Mapeamento (inverso do OddsApiIoMapeador): escanteios_total_{L} mais/menos -> "Corners Totals" over/under hdp L;
/// escanteios_handicap_{L} casa/fora -> "Corners Spread" home/away hdp L (linha do mandante, a mesma para os dois
/// lados, como pede a doc); cartoes_* -> "Bookings Totals"/"Bookings Spread"; prop_{slug}_{L} -> "Player Props"
/// com o label EXATO (nome do mercado congelado no bilhete) e hdp L.
/// Resultado: won/lost/void/half_won/half_lost -> veredito; pending -> sem veredito; ungradeable -> ingradavel
/// (final so quando o provedor diz final: stats_unavailable antes de 7 dias segue sendo perguntado).
/// </summary>
public sealed class LiquidacaoExternaOddsApiIo : ILiquidacaoExternaPort
{
    private readonly OddsApiIoClient _cliente;
    private readonly OddsApiIoOpcoes _opcoes;
    private readonly ILogger<LiquidacaoExternaOddsApiIo> _log;

    public LiquidacaoExternaOddsApiIo(OddsApiIoClient cliente, IOptions<OddsApiIoOpcoes> opcoes, ILogger<LiquidacaoExternaOddsApiIo> log)
    {
        _cliente = cliente;
        _opcoes = opcoes.Value;
        _log = log;
    }

    public bool Atende(string fixtureId, string tipoMercado)
        => _opcoes.LiquidacaoExterna
           && OddsApiIoMapeador.IdEvento(new FixtureId(fixtureId)) is not null
           && (tipoMercado.StartsWith("escanteios_", StringComparison.Ordinal)
               || tipoMercado.StartsWith("cartoes_", StringComparison.Ordinal)
               || DeTempo(tipoMercado)
               || (_opcoes.Props && tipoMercado.StartsWith("prop_", StringComparison.Ordinal)));

    public async Task<IReadOnlyList<GradeExterna>> GradarAsync(IReadOnlyList<SelecaoGradeExterna> selecoes, CancellationToken ct)
    {
        var vereditos = new List<GradeExterna>(selecoes.Count);
        var enviar = new List<OiSelecaoGrade>();
        foreach (var s in selecoes)
        {
            if (Pedido(s) is { } p) enviar.Add(p);
            else vereditos.Add(new GradeExterna(s.Ref, null, Final: true, Ingradavel: true, Motivo: "mercado sem mapeamento para o grade"));
        }
        if (enviar.Count == 0) return vereditos;
        if (!_cliente.TemChave)
        {
            // Sem chave: nenhum veredito, nada final (tenta de novo quando houver chave).
            vereditos.AddRange(enviar.Select(p => new GradeExterna(p.Ref, null, Final: false, Motivo: "sem chave")));
            return vereditos;
        }

        var grades = await _cliente.GradeAsync(enviar, ct);
        var porRef = grades.Where(g => g.Ref is not null).GroupBy(g => g.Ref!).ToDictionary(g => g.Key, g => g.First());
        foreach (var p in enviar)
        {
            if (!porRef.TryGetValue(p.Ref, out var g))
            {
                vereditos.Add(new GradeExterna(p.Ref, null, Final: false, Motivo: "sem resposta"));
                continue;
            }
            vereditos.Add(Converter(p.Ref, g));
        }
        _log.LogInformation("odds-api.io /settlements/grade: {Enviadas} selecoes, {Finais} finais",
            enviar.Count, vereditos.Count(v => v.Final));
        return vereditos;
    }

    /// <summary>
    /// Mercados de tempo e de ordem dos gols (futebol): o placar final nao decide. primeiro_marcar/ultimo_marcar chegam
    /// aqui so quando os dois times marcaram (0-0 e "so um marcou" o motor interno ja liquidou).
    /// </summary>
    public static bool DeTempo(string tipo)
        => tipo.StartsWith("primeiro_tempo_", StringComparison.Ordinal) || tipo.StartsWith("segundo_tempo_", StringComparison.Ordinal)
           || tipo is "intervalo_final" or "primeiro_marcar" or "ultimo_marcar";

    private static string? Lado(string opcao) => opcao switch
    {
        "casa" => "home", "empate" => "draw", "fora" => "away", "nenhum" => "none",
        "mais" => "over", "menos" => "under", "sim" => "yes", "nao" => "no", _ => null,
    };

    /// <summary>
    /// Tempo/ordem dos gols -> grade (doc /guides/settlement): "ML HT"/"ML 2H" home/draw/away; "Totals HT"/"Totals 2H"
    /// over/under + hdp; "Both Teams To Score HT" yes/no; "Half Time / Full Time" par "home/draw" (intervalo/final);
    /// "First/Last Team To Score" home/away/none.
    /// </summary>
    private static OiSelecaoGrade? PedidoDeTempo(string referencia, long eventId, string tipo, string opcao)
    {
        decimal? Hdp(string prefixo) => decimal.TryParse(tipo[prefixo.Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var l) ? l : null;
        (string Market, decimal? Hdp, bool ComLinha)? alvo = tipo switch
        {
            "primeiro_tempo_1x2" => (OddsApiIoMapeador.MercadoMLHT, null, false),
            "segundo_tempo_1x2" => (OddsApiIoMapeador.MercadoML2H, null, false),
            "primeiro_tempo_ambas_marcam" => (OddsApiIoMapeador.MercadoBttsHT, null, false),
            "primeiro_marcar" => (OddsApiIoMapeador.MercadoPrimeiroMarcar, null, false),
            "ultimo_marcar" => (OddsApiIoMapeador.MercadoUltimoMarcar, null, false),
            "intervalo_final" => (OddsApiIoMapeador.MercadoHTFT, null, false),
            _ when tipo.StartsWith("primeiro_tempo_total_", StringComparison.Ordinal) => (OddsApiIoMapeador.MercadoTotalsHT, Hdp("primeiro_tempo_total_"), true),
            _ when tipo.StartsWith("segundo_tempo_total_", StringComparison.Ordinal) => (OddsApiIoMapeador.MercadoTotals2H, Hdp("segundo_tempo_total_"), true),
            _ => null,
        };
        if (alvo is not { } a || (a.ComLinha && a.Hdp is null)) return null;
        string? side = tipo == "intervalo_final"
            ? opcao.Split('-') is [var ht, var ft] && Lado(ht) is { } l1 && Lado(ft) is { } l2 && l1 != "none" && l2 != "none" ? $"{l1}/{l2}" : null
            : Lado(opcao);
        return side is null ? null : new OiSelecaoGrade(referencia, eventId, a.Market, side, a.Hdp);
    }

    /// <summary>Selecao da casa -> selecao do grade; null se o tipo/opcao nao tem par.</summary>
    public OiSelecaoGrade? Pedido(SelecaoGradeExterna s)
    {
        if (OddsApiIoMapeador.IdEvento(new FixtureId(s.FixtureId)) is not { } ev
            || !long.TryParse(ev, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eventId))
            return null;
        var tipo = s.TipoMercado;
        if (DeTempo(tipo)) return PedidoDeTempo(s.Ref, eventId, tipo, s.Opcao);
        var linhaTxt = tipo[(tipo.LastIndexOf('_') + 1)..];
        if (!decimal.TryParse(linhaTxt, NumberStyles.Float, CultureInfo.InvariantCulture, out var linha)) return null;

        string? market = tipo switch
        {
            _ when tipo.StartsWith("escanteios_total_", StringComparison.Ordinal) => OddsApiIoMapeador.MercadoEscanteiosTotal,
            _ when tipo.StartsWith("escanteios_handicap_", StringComparison.Ordinal) => OddsApiIoMapeador.MercadoEscanteiosSpread,
            _ when tipo.StartsWith("cartoes_total_", StringComparison.Ordinal) => OddsApiIoMapeador.MercadoCartoesTotal,
            _ when tipo.StartsWith("cartoes_handicap_", StringComparison.Ordinal) => OddsApiIoMapeador.MercadoCartoesSpread,
            _ when tipo.StartsWith("prop_", StringComparison.Ordinal) && _opcoes.Props => OddsApiIoMapeador.MercadoProps,
            _ => null,
        };
        if (market is null) return null;
        var totais = tipo.Contains("_total_", StringComparison.Ordinal) || market == OddsApiIoMapeador.MercadoProps;
        string? side = (totais, s.Opcao) switch
        {
            (true, "mais") => "over",
            (true, "menos") => "under",
            (false, "casa") => "home",
            (false, "fora") => "away",
            _ => null,
        };
        if (side is null) return null;
        string? label = null;
        if (market == OddsApiIoMapeador.MercadoProps)
        {
            if (string.IsNullOrWhiteSpace(s.NomeMercado)) return null; // sem o label servido, o grade nao acha o jogador
            label = s.NomeMercado.Trim();
        }
        return new OiSelecaoGrade(s.Ref, eventId, market, side, linha, label);
    }

    public static GradeExterna Converter(string referencia, OiGrade g)
    {
        var motivo = g.Reason;
        if (g.ReplacedBy is { } novo) motivo = $"{motivo ?? "event_cancelled"}; reemitido como {novo}";
        return g.Result?.Trim().ToLowerInvariant() switch
        {
            "won" => new GradeExterna(referencia, SettlementResult.Won, true, Motivo: motivo),
            "lost" => new GradeExterna(referencia, SettlementResult.Lost, true, Motivo: motivo),
            "void" => new GradeExterna(referencia, SettlementResult.Void, true, Motivo: motivo),
            "half_won" => new GradeExterna(referencia, SettlementResult.HalfWon, true, Motivo: motivo),
            "half_lost" => new GradeExterna(referencia, SettlementResult.HalfLost, true, Motivo: motivo),
            "ungradeable" => new GradeExterna(referencia, null, g.Final, Ingradavel: true, Motivo: motivo),
            _ => new GradeExterna(referencia, null, Final: false, Motivo: motivo ?? g.Result), // pending/desconhecido
        };
    }
}
