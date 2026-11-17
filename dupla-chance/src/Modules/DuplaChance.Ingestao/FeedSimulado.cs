using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>
/// Feed simulado para dev e testes: tres jogos do Brasileirao, cada um com 1X2, Ambas Marcam e
/// Over/Under 2.5, todos abertos, com precos plausiveis (margem de casa de 5% a 8%).
/// Ids legiveis para testar no Swagger: jogo "fla-cor", mercado "fla-cor:1x2",
/// selecao "fla-cor:1x2:casa".
/// </summary>
public sealed class FeedSimulado : IOddsFeedSource
{
    private const string Competicao = "brasileirao-serie-a";

    // jogo, mandante, visitante, dias ate o jogo, 1X2 (casa/empate/fora), ambas marcam (sim/nao), gols 2.5 (mais/menos)
    private static readonly (string Id, string Mandante, string Visitante, int Dias,
        decimal Casa, decimal Empate, decimal Fora, decimal Sim, decimal Nao, decimal Mais, decimal Menos)[] Jogos =
    {
        ("fla-cor", "Flamengo", "Corinthians", 1, 1.85m, 3.40m, 4.50m, 1.90m, 1.85m, 2.05m, 1.75m),
        ("pal-sao", "Palmeiras", "São Paulo", 2, 2.10m, 3.20m, 3.60m, 2.00m, 1.75m, 2.20m, 1.65m),
        ("gre-int", "Grêmio", "Internacional", 3, 2.40m, 3.10m, 3.00m, 1.80m, 1.95m, 2.10m, 1.70m),
    };

    private readonly TimeProvider _relogio;
    public FeedSimulado(TimeProvider relogio) => _relogio = relogio;

    public string Nome => "simulado";

    public Task<LoteOdds> BuscarAsync(CancellationToken ct = default)
    {
        var agora = _relogio.GetUtcNow();
        var jogos = new List<Fixture>();
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();

        foreach (var j in Jogos)
        {
            var jogoId = new FixtureId(j.Id);
            // 16:00 em Brasilia (19:00 UTC), daqui a alguns dias.
            var inicio = new DateTimeOffset(agora.UtcDateTime.Date.AddDays(j.Dias).AddHours(19), TimeSpan.Zero);
            jogos.Add(new Fixture(jogoId, Competicao, j.Mandante, j.Visitante, inicio, FixtureStatus.Scheduled));

            void Mercado(string tipo, string nome, params (string Id, string Rotulo, decimal Odd)[] opcoes)
            {
                var mercadoId = new MarketId($"{j.Id}:{tipo}");
                mercados.Add(new Market(mercadoId, jogoId, tipo, nome, PriceState.Open));
                foreach (var o in opcoes)
                {
                    var selecaoId = new SelectionId($"{mercadoId.Value}:{o.Id}");
                    selecoes.Add(new Selection(selecaoId, mercadoId, o.Rotulo));
                    precos.Add(new Price(selecaoId, o.Odd, PriceState.Open, Version: 1, AsOf: agora));
                }
            }

            Mercado("1x2", "Resultado final",
                ("casa", j.Mandante, j.Casa), ("empate", "Empate", j.Empate), ("fora", j.Visitante, j.Fora));
            Mercado("ambas_marcam", "Ambas marcam",
                ("sim", "Sim", j.Sim), ("nao", "Não", j.Nao));
            Mercado("total_gols_2.5", "Total de gols 2.5",
                ("mais", "Mais de 2.5", j.Mais), ("menos", "Menos de 2.5", j.Menos));
        }

        return Task.FromResult(new LoteOdds(jogos, mercados, selecoes, precos));
    }
}
