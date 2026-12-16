using System.Globalization;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>
/// ILiquidacaoExternaPort pelo POST /settlements/grade do odds-api.io. Atende SO a cauda longa dos jogos "oi-":
/// escanteios_*, cartoes_* (e prop_* com Feed:OddsApiIo:Props). Mercados de placar (1x2, dupla_chance,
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

    /// <summary>Selecao da casa -> selecao do grade; null se o tipo/opcao nao tem par.</summary>
    public OiSelecaoGrade? Pedido(SelecaoGradeExterna s)
    {
        if (OddsApiIoMapeador.IdEvento(new FixtureId(s.FixtureId)) is not { } ev
            || !long.TryParse(ev, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eventId))
            return null;
        var tipo = s.TipoMercado;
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
