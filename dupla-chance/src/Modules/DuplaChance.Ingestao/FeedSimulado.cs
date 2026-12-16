using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao;

/// <summary>
/// Feed simulado para dev e testes: oito jogos (seis do Brasileirao e dois da Premier League, para
/// exercitar o agrupamento por liga/pais), cada um com sete mercados, todos abertos, com precos
/// plausiveis e coerentes entre si. Cada jogo traz os metadados do API-Football (liga, pais, rodada,
/// estadio, cidade, arbitro) com valores ilustrativos. Escudos: /api/escudos/{slug do time}, servidos
/// pela propria API (cache sob demanda, ver Escudos/); a liga fica sem logo (monograma).
///
/// Ids legiveis, sempre {jogo}:{mercado}:{selecao}, para testar no Swagger: jogo "fla-cor", mercado
/// "fla-cor:1x2", selecao "fla-cor:1x2:casa".
///
/// Mercados por jogo:
/// - "1x2" Resultado final (casa / empate / fora): odds da tabela;
/// - "dupla_chance" Dupla chance (1x / 12 / x2): derivada do 1X2 (soma das probabilidades sem a
///   margem), por isso sempre mais baixa que as odds que ela cobre;
/// - "ambas_marcam" (sim / nao): odds da tabela;
/// - "total_gols_1.5", "total_gols_2.5", "total_gols_3.5" (mais / menos) e "faixa_gols"
///   (0-1 / 2-3 / 4+): derivados de uma Poisson com os gols esperados do jogo, entao as linhas sao
///   consistentes (quanto mais alta a linha, mais cara o "mais").
/// Margem de casa de 6% a 8% em cada mercado.
/// </summary>
public sealed class FeedSimulado : IOddsFeedSource
{
    /// <summary>Margem da casa nos mercados derivados de 2 opcoes (dupla chance usa a mesma, por selecao).</summary>
    private const double MargemDuasOpcoes = 0.06;
    private const double MargemTresOpcoes = 0.08;

    // jogo, mandante, visitante, dias ate o jogo, 1X2 (casa/empate/fora), ambas marcam (sim/nao),
    // gols esperados no jogo (media da Poisson dos totais de gols)
    private static readonly (string Id, string Mandante, string Visitante, int Dias,
        decimal Casa, decimal Empate, decimal Fora, decimal Sim, decimal Nao, double GolsEsperados)[] Jogos =
    {
        ("fla-cor", "Flamengo", "Corinthians", 1, 1.85m, 3.40m, 4.50m, 1.90m, 1.85m, 2.6),
        ("pal-sao", "Palmeiras", "São Paulo", 2, 2.10m, 3.20m, 3.60m, 2.00m, 1.75m, 2.4),
        ("gre-int", "Grêmio", "Internacional", 3, 2.40m, 3.10m, 3.00m, 1.80m, 1.95m, 2.5),
        ("cam-cru", "Atlético-MG", "Cruzeiro", 3, 2.05m, 3.30m, 3.70m, 1.85m, 1.90m, 2.5),
        ("ars-che", "Arsenal", "Chelsea", 4, 2.05m, 3.50m, 3.50m, 1.80m, 1.95m, 2.7),
        ("for-cea", "Fortaleza", "Ceará", 4, 2.00m, 3.20m, 3.90m, 2.05m, 1.72m, 2.2),
        ("bot-flu", "Botafogo", "Fluminense", 5, 2.20m, 3.20m, 3.30m, 1.88m, 1.88m, 2.5),
        ("liv-mci", "Liverpool", "Manchester City", 6, 2.30m, 3.60m, 2.90m, 1.62m, 2.20m, 3.1),
    };

    /// <summary>
    /// Metadados ilustrativos de cada jogo, nos campos do API-Football (ver Fixture). Arbitros e rodadas
    /// sao plausiveis, nao a escala real.
    /// </summary>
    private sealed record Metadados(
        string Competicao, string Liga, string Pais, string Rodada,
        string Estadio, string Cidade, string Arbitro, string ArbitroPais);

    private static Metadados Brasileirao(string estadio, string cidade, string arbitro)
        => new("simulado:soccer_brazil_campeonato", "Brasileirão Série A", "Brasil", "Rodada 32", estadio, cidade, arbitro, "BRA");

    private static Metadados PremierLeague(string estadio, string cidade, string arbitro)
        => new("simulado:soccer_epl", "Premier League", "Inglaterra", "Rodada 14", estadio, cidade, arbitro, "ENG");

    private static readonly Dictionary<string, Metadados> MetadadosPorJogo = new()
    {
        ["fla-cor"] = Brasileirao("Maracanã", "Rio de Janeiro", "Wilton Pereira Sampaio"),
        ["pal-sao"] = Brasileirao("Allianz Parque", "São Paulo", "Raphael Claus"),
        ["gre-int"] = Brasileirao("Arena do Grêmio", "Porto Alegre", "Anderson Daronco"),
        ["cam-cru"] = Brasileirao("Arena MRV", "Belo Horizonte", "Bruno Arleu de Araújo"),
        ["ars-che"] = PremierLeague("Emirates Stadium", "Londres", "Michael Oliver"),
        ["for-cea"] = Brasileirao("Arena Castelão", "Fortaleza", "Ramon Abatti Abel"),
        ["bot-flu"] = Brasileirao("Estádio Nilton Santos", "Rio de Janeiro", "Paulo César Zanovelli"),
        ["liv-mci"] = PremierLeague("Anfield", "Liverpool", "Anthony Taylor"),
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
            var meta = MetadadosPorJogo[j.Id];
            jogos.Add(new Fixture(jogoId, meta.Competicao, j.Mandante, j.Visitante, inicio, FixtureStatus.Scheduled,
                Liga: meta.Liga, Pais: meta.Pais, Rodada: meta.Rodada,
                LigaLogoUrl: null,
                MandanteLogoUrl: Escudos.SlugEscudo.Url(j.Mandante), VisitanteLogoUrl: Escudos.SlugEscudo.Url(j.Visitante),
                Estadio: meta.Estadio, Cidade: meta.Cidade,
                Arbitro: meta.Arbitro, ArbitroPais: meta.ArbitroPais));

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

            // Probabilidades "justas" do 1X2 (tira a margem normalizando) -> dupla chance.
            var (pCasa, pEmpate, pFora) = SemMargem(j.Casa, j.Empate, j.Fora);
            Mercado("dupla_chance", "Dupla chance",
                ("1x", $"{j.Mandante} ou empate", Odd(pCasa + pEmpate, MargemDuasOpcoes)),
                ("12", $"{j.Mandante} ou {j.Visitante}", Odd(pCasa + pFora, MargemDuasOpcoes)),
                ("x2", $"Empate ou {j.Visitante}", Odd(pEmpate + pFora, MargemDuasOpcoes)));

            Mercado("ambas_marcam", "Ambas marcam",
                ("sim", "Sim", j.Sim), ("nao", "Não", j.Nao));

            foreach (var linha in new[] { 1, 2, 3 }) // linhas 1.5, 2.5 e 3.5
            {
                var pMenos = PoissonAcumulada(j.GolsEsperados, linha); // ate `linha` gols
                Mercado($"total_gols_{linha}.5", $"Total de gols {linha}.5",
                    ("mais", $"Mais de {linha}.5", Odd(1 - pMenos, MargemDuasOpcoes)),
                    ("menos", $"Menos de {linha}.5", Odd(pMenos, MargemDuasOpcoes)));
            }

            var ate1 = PoissonAcumulada(j.GolsEsperados, 1);
            var ate3 = PoissonAcumulada(j.GolsEsperados, 3);
            Mercado("faixa_gols", "Total de gols (faixa)",
                ("0-1", "0 a 1 gol", Odd(ate1, MargemTresOpcoes)),
                ("2-3", "2 a 3 gols", Odd(ate3 - ate1, MargemTresOpcoes)),
                ("4+", "4 gols ou mais", Odd(1 - ate3, MargemTresOpcoes)));
        }

        return Task.FromResult(new LoteOdds(jogos, mercados, selecoes, precos));
    }

    /// <summary>Probabilidades implicitas do 1X2 normalizadas (sem a margem da casa).</summary>
    private static (double Casa, double Empate, double Fora) SemMargem(decimal casa, decimal empate, decimal fora)
    {
        double c = 1 / (double)casa, e = 1 / (double)empate, f = 1 / (double)fora;
        var soma = c + e + f;
        return (c / soma, e / soma, f / soma);
    }

    /// <summary>Odd com margem: 1 / (p x (1 + margem)), duas casas, nunca abaixo de 1.01.</summary>
    private static decimal Odd(double probabilidade, double margem)
        => Math.Max(1.01m, Math.Round((decimal)(1 / (probabilidade * (1 + margem))), 2));

    /// <summary>P(N &lt;= k) para N ~ Poisson(media).</summary>
    private static double PoissonAcumulada(double media, int k)
    {
        double termo = Math.Exp(-media), soma = termo;
        for (var i = 1; i <= k; i++)
        {
            termo *= media / i;
            soma += termo;
        }
        return soma;
    }
}
