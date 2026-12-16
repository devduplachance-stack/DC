using DuplaChance.Shared.Contracts;
using System.Text.RegularExpressions;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Orquestrador;

/// <summary>
/// Uma linha do relatorio (um mercado ou uma liga).
/// <list type="bullet">
/// <item>HoldTeorico: sobre as SIMPLES com prob. justa no aceite, ponderado pelo valor: soma(valor x (1 - odd x p_aceite)) / soma(valor)
/// (a margem embutida no preco aceito).</item>
/// <item>Ggr / HoldReal: SIMPLES liquidadas (atribuicao limpa a um mercado): GGR = apostado - pago; HoldReal = GGR / apostado.</item>
/// <item>ClvMedio: selecoes (simples ou pernas de multipla, fora de bloco same-game) com prob. justa no aceite e no
/// fechamento: media de odd x p_fechamento - 1. Positivo = o apostador bateu o fechamento (ruim para a casa).
/// VariacaoProbMedia: media de p_fechamento - p_aceite (positivo = o mercado andou a favor do apostador).</item>
/// </list>
/// </summary>
public sealed record LinhaRelatorioPrecificacao(
    string Grupo, int Selecoes, int ComProbAceite, decimal? HoldTeorico,
    int SimplesLiquidadas, decimal Apostado, decimal Pago, decimal Ggr, decimal? HoldReal,
    int ComClv, decimal? ClvMedio, decimal? VariacaoProbMedia);

/// <param name="Modelo">Cobertura do modelo de gols no ultimo ciclo pre-jogo do feed (jogos com modelo calibrado); null sem feed real.</param>
public sealed record RelatorioPrecificacaoResposta(
    DateTimeOffset De, DateTimeOffset Ate, LinhaRelatorioPrecificacao Total,
    IReadOnlyList<LinhaRelatorioPrecificacao> PorMercado, IReadOnlyList<LinhaRelatorioPrecificacao> PorLiga,
    CoberturaModeloGols? Modelo = null);

/// <summary>
/// Hold teorico x GGR real e CLV por mercado e por liga (backoffice, so gestao). Le os bilhetes criados no periodo;
/// mercado = tipo sem a linha (total_gols_2.5 -> total_gols), liga = a competicao congelada no aceite.
/// </summary>
public sealed class RelatorioPrecificacao
{
    private static readonly Regex Linha = new(@"_[+-]?\d+(\.\d+)?$", RegexOptions.Compiled);
    private readonly OrquestradorDbContext _db;
    private readonly ICoberturaModeloPort? _modelo;

    public RelatorioPrecificacao(OrquestradorDbContext db, ICoberturaModeloPort? modelo = null)
    {
        _db = db;
        _modelo = modelo;
    }

    public static string GrupoMercado(BilheteSelecao s)
        => Linha.Replace(AvaliadorMercado.TipoEOpcao(s.FixtureId, s.MarketId, s.SelectionId).Tipo, "");

    public RelatorioPrecificacaoResposta Gerar(DateTimeOffset de, DateTimeOffset ate)
    {
        // Filtro de data no cliente: o SQLite dos testes nao traduz comparacao de DateTimeOffset.
        var itens = _db.Bilhetes.AsQueryable()
            .Select(b => new { b.Id, b.Tipo, b.Valor, b.ValorPago, b.Status, b.CriadoEm, b.Selecoes })
            .AsEnumerable()
            .Where(b => b.CriadoEm >= de && b.CriadoEm < ate)
            .SelectMany(b => b.Selecoes.Where(s => s.PernaSameGame is null)
                .Select(s => new Item(s, b.Tipo == BetType.Simples, b.Valor, b.Status != StatusBilhete.Aberto ? b.ValorPago ?? 0m : null)))
            .ToList();

        // Fechamento persistido (fechamento_clv) conta tambem para a selecao que nao o recebeu na liquidacao (ex.: ainda
        // aberta, liquidada a mao, ou liquidada antes da captura duravel existir).
        var jogos = itens.Select(i => i.S.FixtureId).Distinct().ToList();
        var persistidos = jogos.Count == 0 ? new Dictionary<string, decimal>()
            : _db.FechamentosClv.Where(f => jogos.Contains(f.FixtureId)).ToDictionary(f => f.SelectionId, f => f.ProbJusta);
        itens = itens.Select(i => i with
        {
            Fechamento = i.S.ProbJustaFechamento ?? (persistidos.TryGetValue(i.S.SelectionId, out var p) ? p : null),
        }).ToList();

        return new RelatorioPrecificacaoResposta(de, ate, Linhar("total", itens),
            itens.GroupBy(i => GrupoMercado(i.S)).OrderBy(g => g.Key).Select(g => Linhar(g.Key, g.ToList())).ToList(),
            itens.GroupBy(i => i.S.Competicao ?? "(sem liga)").OrderBy(g => g.Key).Select(g => Linhar(g.Key, g.ToList())).ToList(),
            _modelo?.Atual());
    }

    private sealed record Item(BilheteSelecao S, bool Simples, decimal Valor, decimal? Pago, decimal? Fechamento = null);

    private static LinhaRelatorioPrecificacao Linhar(string grupo, IReadOnlyList<Item> itens)
    {
        var teorico = itens.Where(i => i.Simples && i.S.ProbJustaAceite is not null).ToList();
        var stakeTeorico = teorico.Sum(i => i.Valor);
        decimal? holdTeorico = stakeTeorico > 0m
            ? Math.Round(teorico.Sum(i => i.Valor * (1m - i.S.Odd * i.S.ProbJustaAceite!.Value)) / stakeTeorico, 6) : null;

        var liquidadas = itens.Where(i => i.Simples && i.Pago is not null).ToList();
        var apostado = liquidadas.Sum(i => i.Valor);
        var pago = liquidadas.Sum(i => i.Pago!.Value);

        var clv = itens.Where(i => i.S.ProbJustaAceite is not null && i.Fechamento is not null).ToList();
        return new LinhaRelatorioPrecificacao(
            grupo, itens.Count, itens.Count(i => i.S.ProbJustaAceite is not null), holdTeorico,
            liquidadas.Count, apostado, pago, apostado - pago, apostado > 0m ? Math.Round((apostado - pago) / apostado, 6) : null,
            clv.Count,
            clv.Count > 0 ? Math.Round(clv.Average(i => i.S.Odd * i.Fechamento!.Value - 1m), 6) : null,
            clv.Count > 0 ? Math.Round(clv.Average(i => i.Fechamento!.Value - i.S.ProbJustaAceite!.Value), 6) : null);
    }
}
