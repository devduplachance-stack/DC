using System.Globalization;
using DuplaChance.Ingestao.TheOddsApi;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao;

/// <summary>Simulador ao vivo (secao "SimuladorAoVivo"). Os intervalos sao sorteados entre Min e Max.</summary>
public sealed class SimuladorAoVivoOpcoes
{
    public const string Secao = "SimuladorAoVivo";

    /// <summary>Quantos jogos do book ficam ao vivo (os que comecam primeiro).</summary>
    public int Jogos { get; set; } = 2;

    public double PassoSegundos { get; set; } = 1;
    public double MovimentoMinSegundos { get; set; } = 3;
    public double MovimentoMaxSegundos { get; set; } = 6;
    public double EventoMinSegundos { get; set; } = 30;
    public double EventoMaxSegundos { get; set; } = 90;
    public double SuspensaoMinSegundos { get; set; } = 8;
    public double SuspensaoMaxSegundos { get; set; } = 12;

    /// <summary>Quanto tempo o jogo fica ao vivo antes do encerrador fechar com o placar final.</summary>
    public double DuracaoMinSegundos { get; set; } = 180;
    public double DuracaoMaxSegundos { get; set; } = 360;

    /// <summary>
    /// Poe UM jogo de tenis (ATP, simulado) ao vivo, fora das vagas de Jogos: Vencedor, Total de games e
    /// Handicap de games; ao encerrar, publica a contagem de games e os sets. Ligado por Feed:Tenis:Habilitado
    /// (ver SimuladorAoVivo). Terminado um, entra outro (ids novos: o book nao reaproveita jogo encerrado).
    /// </summary>
    public bool Tenis { get; set; }

    /// <summary>
    /// Com Tenis: o PROXIMO jogo de tenis simulado (um so) termina por DESISTENCIA no meio do 2o set (1 set
    /// completo): publica StatusEncerramento.Desistencia com os games jogados, o set completo e quem avanca
    /// (quem liderava em games; o outro desiste). Os seguintes terminam normalmente. Para demonstrar a regra.
    /// </summary>
    public bool TenisDesistencia { get; set; }
}

/// <summary>
/// Fonte de resultados da Ingestao (IFonteResultado): quem sabe que um jogo terminou publica aqui. Hoje,
/// o encerrador do simulador ao vivo; o adapter do feed real (canal de placar/status) publica o mesmo
/// JogoEncerrado quando entrar, sem mexer em quem liquida. Singleton, registrado com qualquer feed.
/// </summary>
public sealed class FonteResultados : IFonteResultado
{
    public event Action<JogoEncerrado>? JogoEncerrado;

    public void Publicar(JogoEncerrado fim) => JogoEncerrado?.Invoke(fim);
}

/// <summary>
/// Motor do simulador ao vivo, sem timer (testavel com Random de semente e relogio controlado): cada
/// Passo marca os jogos ao vivo que faltam e, por jogo, move as odds, dispara um "evento" (suspende os
/// mercados) ou reabre os mercados com as odds deslocadas. Escreve no book SO por Atualizar(LoteOdds),
/// a mesma operacao da rota /simular: os deltas saem pelo barramento -> SSE -> navegador sozinhos.
///
/// Coerencia: as odds de um mercado mexem pelas probabilidades implicitas (1/odd). Uma selecao ganha
/// probabilidade e as outras perdem na mesma proporcao, mantendo a soma (a margem da casa); entao, no
/// 1x2, uma encurta e as outras alongam. Odd minima 1.01.
/// </summary>
public sealed class MotorAoVivo
{
    public const decimal OddMinima = 1.01m;

    /// <summary>Mercados derivados de outro (dupla chance sai do 1x2): nao vao ao vivo, fecham no inicio.</summary>
    private static readonly HashSet<string> TiposSoPreJogo = ["dupla_chance"];

    private readonly PriceBook _book;
    private readonly Random _sorte;
    private readonly SimuladorAoVivoOpcoes _op;
    private readonly Action<JogoEncerrado>? _aoEncerrar;
    private readonly Dictionary<FixtureId, EstadoJogo> _estados = new();
    private readonly HashSet<FixtureId> _encerrados = new();

    private sealed class EstadoJogo
    {
        public DateTimeOffset ProximoMovimento;
        public DateTimeOffset ProximoEvento;
        public DateTimeOffset EncerraEm;
        public DateTimeOffset? ReabreEm;
        public Evento? Pendente;
        public int GolsCasa;   // tenis: games ja revelados de cada jogador
        public int GolsFora;
        public PartidaTenis? Tenis;
    }

    /// <summary>
    /// Partida de tenis sorteada no inicio (melhor de 3 sets, tie-break no 6-6) e revelada aos poucos ao
    /// longo da duracao ao vivo. Games: true = game do mandante, na ordem.
    /// </summary>
    public sealed record PartidaTenis(IReadOnlyList<bool> Games, IReadOnlyList<(int Casa, int Fora)> Sets)
    {
        public DateTimeOffset Inicio { get; init; }
        public int Revelados { get; set; }
        public int ProximoRevelado { get; set; }
        public int GamesCasa => Games.Count(g => g);
        public int GamesFora => Games.Count - GamesCasa;
        public int SetsCasa => Sets.Count(s => s.Casa > s.Fora);
        public int SetsFora => Sets.Count - SetsCasa;
        /// <summary>Desistencia: quem avanca ("casa"/"fora"); Games e Sets param ali (Sets = so os completos).</summary>
        public string? Avanca { get; init; }
    }

    /// <summary>
    /// Corta a partida no meio do 2o set: o 1o set completo e de 1 ao (games do 2o set - 1) games do 2o.
    /// Quem lidera em games ate ali avanca (empate: o mandante); o outro desiste.
    /// </summary>
    public static PartidaTenis ComDesistencia(PartidaTenis p, Random sorte)
    {
        var primeiro = p.Sets[0].Casa + p.Sets[0].Fora;
        var segundo = p.Sets[1].Casa + p.Sets[1].Fora;
        var corte = primeiro + sorte.Next(1, segundo); // 1..segundo-1 games no 2o set: nunca o completa
        var games = p.Games.Take(corte).ToList();
        var casa = games.Count(g => g);
        return new PartidaTenis(games, [p.Sets[0]]) { Avanca = casa >= games.Count - casa ? "casa" : "fora" };
    }

    /// <summary>Lance que suspendeu os mercados; a reabertura desloca as odds de acordo.</summary>
    public enum Evento { GolMandante, GolVisitante, Escanteio, GamesMandante, GamesVisitante }

    /// <summary>Jogo de tenis simulado: id "atp-sim-{n}", torneio ATP Finals (sport_key de tenis ATP).</summary>
    public const string PrefixoJogoTenis = "atp-sim-";
    public const string SportKeyTenis = "tennis_atp_finals";

    private static readonly (string Casa, string Fora)[] DuplasTenis =
    [
        ("Rafael Moreira", "Nikolai Varga"),
        ("Tomás Ferraz", "Jonas Lindqvist"),
        ("Mateo Ruiz", "Kenji Arai"),
        ("Lucas Duarte", "Pieter de Wit"),
    ];

    private int _tenisCriados;
    private bool _desistenciaEmitida;

    /// <param name="aoEncerrar">Encerrador: recebe o fim de jogo com o placar (FonteResultados.Publicar).</param>
    public MotorAoVivo(PriceBook book, Random sorte, SimuladorAoVivoOpcoes opcoes, Action<JogoEncerrado>? aoEncerrar = null)
    {
        _book = book;
        _sorte = sorte;
        _op = opcoes;
        _aoEncerrar = aoEncerrar;
    }

    public IReadOnlyCollection<FixtureId> JogosAoVivo => _estados.Keys;
    public IReadOnlyCollection<FixtureId> JogosEncerrados => _encerrados;

    /// <summary>Placar corrente de um jogo ao vivo (gols dos eventos simulados).</summary>
    public (int Casa, int Fora)? Placar(FixtureId jogo)
        => _estados.TryGetValue(jogo, out var e) ? (e.GolsCasa, e.GolsFora) : null;

    public void Passo(DateTimeOffset agora)
    {
        var book = _book.Listar();
        if (book.Count == 0)
            return; // seed ainda nao rodou
        if (_op.Tenis && !_estados.Values.Any(e => e.Tenis is not null))
        {
            CriarJogoTenis(agora);
            book = _book.Listar();
        }

        // Jogo que saiu do book ou terminou por fora (ex.: rota de dev /encerrar): libera a vaga.
        foreach (var id in _estados.Keys.ToList())
            if (book.FirstOrDefault(j => j.Jogo.Id == id) is not { } j || j.Jogo.Status is FixtureStatus.Finished or FixtureStatus.Abandoned)
            {
                _estados.Remove(id);
                _encerrados.Add(id);
            }

        MarcarAoVivo(book, agora);
        book = _book.Listar(); // com o mercado de linha de quarto que a marcacao pode ter criado

        foreach (var jogo in book.Where(j => _estados.ContainsKey(j.Jogo.Id)))
        {
            var e = _estados[jogo.Jogo.Id];
            var mercados = jogo.Mercados.Where(m => m.Mercado.AoVivo).ToList();
            if (mercados.Count == 0)
                continue;

            if (e.ReabreEm is { } reabre)
            {
                if (agora >= reabre)
                    Reabrir(jogo, mercados, e, agora);
                continue; // suspenso: nada mexe ate reabrir
            }

            // Encerrador: passou do tempo ao vivo (e nao esta suspenso) -> Finished + JogoEncerrado.
            if (agora >= e.EncerraEm)
            {
                Encerrar(jogo, e, agora);
                continue;
            }

            if (agora >= e.ProximoEvento)
            {
                Suspender(mercados, e, agora);
                continue;
            }

            if (agora >= e.ProximoMovimento)
            {
                Mover(mercados, agora);
                e.ProximoMovimento = agora + Entre(_op.MovimentoMinSegundos, _op.MovimentoMaxSegundos);
            }
        }
    }

    /// <summary>
    /// Os N primeiros jogos (por inicio) viram Live, com inicio no passado, e os mercados deles viram ao
    /// vivo. Se algo no book desfez a marca (ex.: um lote novo do feed), marca de novo.
    /// </summary>
    private void MarcarAoVivo(IReadOnlyList<JogoNoBook> book, DateTimeOffset agora)
    {
        // Os que ja estao ao vivo e, se faltar, os proximos agendados (jogo encerrado nao volta).
        // O jogo de tenis simulado fica fora das vagas (Jogos): ele ja nasce ao vivo, com os mercados dele.
        var candidatos = book.Where(j => !(_estados.TryGetValue(j.Jogo.Id, out var e) && e.Tenis is not null)).ToList();
        var escolhidos = candidatos.Where(j => _estados.ContainsKey(j.Jogo.Id))
            .Concat(candidatos.Where(j => !_estados.ContainsKey(j.Jogo.Id) && !_encerrados.Contains(j.Jogo.Id)
                                    && j.Jogo.Status is FixtureStatus.Scheduled or FixtureStatus.Live))
            .Take(Math.Max(0, _op.Jogos))
            .ToList();

        var jogos = new List<Fixture>();
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        foreach (var j in escolhidos)
        {
            if (j.Jogo.Status != FixtureStatus.Live)
            {
                // Comecou ha 10-60 min, para a vitrine mostrar o jogo em andamento.
                var inicio = agora - TimeSpan.FromMinutes(_sorte.Next(10, 61));
                jogos.Add(j.Jogo with { Status = FixtureStatus.Live, Inicio = inicio });
            }
            mercados.AddRange(j.Mercados
                .Where(m => !m.Mercado.AoVivo && !TiposSoPreJogo.Contains(m.Mercado.Tipo))
                .Select(m => m.Mercado with { AoVivo = true }));
            if (MercadoLinhaDeQuarto(j, agora) is { } quarto)
            {
                mercados.Add(quarto.Mercado);
                selecoes.AddRange(quarto.Selecoes);
                precos.AddRange(quarto.Precos);
            }

            if (!_estados.ContainsKey(j.Jogo.Id))
                _estados[j.Jogo.Id] = new EstadoJogo
                {
                    ProximoMovimento = agora + Entre(_op.MovimentoMinSegundos, _op.MovimentoMaxSegundos),
                    ProximoEvento = agora + Entre(_op.EventoMinSegundos, _op.EventoMaxSegundos),
                    EncerraEm = agora + Entre(_op.DuracaoMinSegundos, _op.DuracaoMaxSegundos),
                };
        }

        if (jogos.Count > 0 || mercados.Count > 0)
            _book.Atualizar(new LoteOdds(jogos, mercados, selecoes, precos), agora);
    }

    /// <summary>Linha de quarto que o simulador poe nos jogos ao vivo (handicap asiatico do mandante).</summary>
    public const string TipoLinhaDeQuarto = "handicap_-0.75";

    /// <summary>
    /// Handicap asiatico -0.75 (mandante) / +0.75 (visitante), para demonstrar a liquidacao em duas metades
    /// (-0.5 e -1.0): vitoria do mandante por 1 = meio ganho de um lado, meio perdido do outro. Odds
    /// justas por Poisson (gols esperados 2.6, repartidos pelo 1x2 do book) com 6% de margem. Null se o
    /// jogo ja tem o mercado ou nao tem o 1x2 completo.
    /// </summary>
    private static (Market Mercado, List<Selection> Selecoes, List<Price> Precos)? MercadoLinhaDeQuarto(JogoNoBook j, DateTimeOffset agora)
    {
        if (j.Mercados.Any(m => m.Mercado.Tipo == TipoLinhaDeQuarto))
            return null;
        var x12 = j.Mercados.FirstOrDefault(m => m.Mercado.Tipo == "1x2");
        if (x12 is null || x12.Selecoes.Count != 3 || x12.Selecoes.Any(s => s.Preco is null))
            return null;

        double pc = 1 / (double)x12.Selecoes[0].Preco!.Odd, pf = 1 / (double)x12.Selecoes[2].Preco!.Odd;
        const double gols = 2.6;
        double lc = gols * pc / (pc + pf), lf = gols - lc;
        // Distribuicao da margem do mandante (gols casa - gols fora), Poisson independentes ate 10 gols.
        double p1 = 0, p2 = 0, pAteZero = 0;
        for (var c = 0; c <= 10; c++)
            for (var f = 0; f <= 10; f++)
            {
                var p = Poisson(lc, c) * Poisson(lf, f);
                var margem = c - f;
                if (margem >= 2) p2 += p;
                else if (margem == 1) p1 += p;
                else pAteZero += p;
            }
        // Retorno esperado com margem 6%: mandante ganha inteiro com +2 e meio com +1 (meio push);
        // visitante ganha inteiro com margem <= 0 e devolve meio com +1 (meio perdido).
        const double retorno = 1 / 1.06;
        decimal Odd(double ganhaInteiro) => Math.Max(OddMinima, Math.Round((decimal)((retorno - p1 / 2) / ganhaInteiro), 2));
        var oddCasa = Odd(p2 + p1 / 2);
        var oddFora = Odd(pAteZero);

        var mercado = new Market(new MarketId($"{j.Jogo.Id.Value}:{TipoLinhaDeQuarto}"), j.Jogo.Id, TipoLinhaDeQuarto,
            $"Handicap asiático ({j.Jogo.Mandante} -0.75)", PriceState.Open, AoVivo: true);
        var casa = new Selection(new SelectionId($"{mercado.Id.Value}:casa"), mercado.Id, $"{j.Jogo.Mandante} -0.75");
        var fora = new Selection(new SelectionId($"{mercado.Id.Value}:fora"), mercado.Id, $"{j.Jogo.Visitante} +0.75");
        return (mercado, [casa, fora],
            [new Price(casa.Id, oddCasa, PriceState.Open, 1, agora), new Price(fora.Id, oddFora, PriceState.Open, 1, agora)]);
    }

    /// <summary>
    /// Poe no book um jogo de tenis ao vivo (0-0, comecando agora): Vencedor, Total de games e Handicap de
    /// games (linha .5 e uma de quarto), com odds justas por Monte Carlo da propria partida (margem 6%). A
    /// partida que vale e sorteada aqui e revelada aos poucos ate o encerramento.
    /// </summary>
    private void CriarJogoTenis(DateTimeOffset agora)
    {
        var n = ++_tenisCriados;
        var (casa, fora) = DuplasTenis[(n - 1) % DuplasTenis.Length];
        var id = new FixtureId($"{PrefixoJogoTenis}{n}");
        var forca = 0.42 + _sorte.NextDouble() * 0.16; // chance do mandante em cada game

        var mc = new Random(_sorte.Next());
        var amostras = Enumerable.Range(0, 3000).Select(_ => SimularPartida(mc, forca)).ToList();
        var partida = SimularPartida(_sorte, forca);
        if (_op.TenisDesistencia && !_desistenciaEmitida)
        {
            partida = ComDesistencia(partida, _sorte);
            _desistenciaEmitida = true;
        }

        var jogo = new Fixture(id, $"simulado:{SportKeyTenis}", casa, fora, agora, FixtureStatus.Live,
            Liga: LigasTheOddsApi.NomeTorneioAtp(SportKeyTenis));
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        void Mercado(string tipo, string nome, params (string Id, string Rotulo, decimal Odd)[] opcoes)
        {
            var mercadoId = new MarketId($"{id.Value}:{tipo}");
            mercados.Add(new Market(mercadoId, id, tipo, nome, PriceState.Open, AoVivo: true));
            foreach (var o in opcoes)
            {
                var selecaoId = new SelectionId($"{mercadoId.Value}:{o.Id}");
                selecoes.Add(new Selection(selecaoId, mercadoId, o.Rotulo));
                precos.Add(new Price(selecaoId, o.Odd, PriceState.Open, 1, agora));
            }
        }

        var pCasa = amostras.Count(a => a.SetsCasa > a.SetsFora) / (double)amostras.Count;
        Mercado(TheOddsApiMapeador.TipoVencedorTenis, "Vencedor",
            ("casa", casa, OddComMargem(pCasa)), ("fora", fora, OddComMargem(1 - pCasa)));

        // Total de games: linha .5 mais equilibrada em volta da mediana.
        var totais = amostras.Select(a => (double)a.Games.Count).ToList();
        var linhaTotal = MaisEquilibrada(totais, Mediana(totais), (v, x) => v - x);
        var lt = LinhaTexto(linhaTotal);
        Mercado($"total_games_{lt}", $"Total de games {lt}",
            ("mais", $"Mais de {lt} games", OddJusta(totais, linhaTotal, (v, x) => v - x)),
            ("menos", $"Menos de {lt} games", OddJusta(totais, linhaTotal, (v, x) => x - v)));

        // Handicap de games do mandante: a .5 mais equilibrada e uma de quarto (+0.25 sobre ela).
        var margens = amostras.Select(a => (double)(a.GamesCasa - a.GamesFora)).ToList();
        var linhaHcp = MaisEquilibrada(margens, -Mediana(margens), (d, x) => d + x);
        foreach (var l in new[] { linhaHcp, linhaHcp + 0.25m })
        {
            string lm = LinhaComSinal(l), lv = LinhaComSinal(-l);
            Mercado($"handicap_games_{lm}", $"Handicap de games ({casa} {lm})",
                ("casa", $"{casa} {lm} games", OddJusta(margens, l, (d, x) => d + x)),
                ("fora", $"{fora} {lv} games", OddJusta(margens, l, (d, x) => -d - x)));
        }

        _book.Atualizar(new LoteOdds([jogo], mercados, selecoes, precos), agora);
        _estados[id] = new EstadoJogo
        {
            ProximoMovimento = agora + Entre(_op.MovimentoMinSegundos, _op.MovimentoMaxSegundos),
            ProximoEvento = agora + Entre(_op.EventoMinSegundos, _op.EventoMaxSegundos),
            EncerraEm = agora + Entre(_op.DuracaoMinSegundos, _op.DuracaoMaxSegundos),
            Tenis = partida with { Inicio = agora },
        };
    }

    /// <summary>
    /// Melhor de 3 sets; set a 6 com 2 de vantagem, tie-break (vale 1 game, 7-6) no 6-6. Cada game e do
    /// mandante com chance `forca` (independentes: simples, mas da totais e margens plausiveis, ~18-30 games).
    /// </summary>
    public static PartidaTenis SimularPartida(Random sorte, double forca)
    {
        var games = new List<bool>();
        var sets = new List<(int, int)>();
        int setsC = 0, setsF = 0;
        while (setsC < 2 && setsF < 2)
        {
            int c = 0, f = 0;
            while (!((c >= 6 || f >= 6) && Math.Abs(c - f) >= 2) && !(c == 7 || f == 7))
            {
                var doMandante = sorte.NextDouble() < forca;
                games.Add(doMandante);
                if (doMandante) c++; else f++;
            }
            sets.Add((c, f));
            if (c > f) setsC++; else setsF++;
        }
        return new PartidaTenis(games, sets);
    }

    private const double RetornoComMargem = 1 / 1.06;

    private static decimal OddComMargem(double p)
        => Math.Clamp(Math.Round((decimal)(RetornoComMargem / Math.Clamp(p, 0.02, 0.98)), 2), OddMinima, 50m);

    /// <summary>
    /// Odd justa (com a margem) de uma selecao de linha: em cada amostra, a margem(valor, x) &gt; 0 ganha, = 0
    /// devolve, &lt; 0 perde; linha de quarto em duas metades (linha -/+ 0.25), como a liquidacao.
    /// </summary>
    private static decimal OddJusta(IReadOnlyList<double> valores, decimal linha, Func<double, double, double> margem)
    {
        var quarto = linha * 2 != decimal.Truncate(linha * 2);
        double[] metades = quarto ? [(double)(linha - 0.25m), (double)(linha + 0.25m)] : [(double)linha, (double)linha];
        double ganha = 0, devolve = 0;
        foreach (var v in valores)
            foreach (var x in metades)
            {
                var m = margem(v, x);
                if (m > 0) ganha += 0.5; else if (m == 0) devolve += 0.5;
            }
        ganha /= valores.Count;
        devolve /= valores.Count;
        return ganha <= 0.01 ? 50m : Math.Clamp(Math.Round((decimal)((RetornoComMargem - devolve) / ganha), 2), OddMinima, 50m);
    }

    /// <summary>Linha .5 (perto do centro) com a chance de ganhar mais perto de 50%.</summary>
    private static decimal MaisEquilibrada(IReadOnlyList<double> valores, double centro, Func<double, double, double> margem)
    {
        var baseLinha = Math.Floor(centro) + 0.5;
        return new[] { baseLinha - 1, baseLinha, baseLinha + 1 }
            .OrderBy(x => Math.Abs(valores.Count(v => margem(v, x) > 0) / (double)valores.Count - 0.5))
            .Select(x => (decimal)x)
            .First();
    }

    private static double Mediana(IReadOnlyList<double> valores)
    {
        var o = valores.OrderBy(v => v).ToList();
        return o[o.Count / 2];
    }

    private static string LinhaTexto(decimal l) => l.ToString("0.0#", CultureInfo.InvariantCulture);
    private static string LinhaComSinal(decimal l) => l > 0 ? $"+{LinhaTexto(l)}" : LinhaTexto(l);

    private static double Poisson(double lambda, int k)
    {
        var p = Math.Exp(-lambda);
        for (var i = 1; i <= k; i++) p *= lambda / i;
        return p;
    }

    /// <summary>Drift pequeno (1-5%) em alguns mercados abertos: uma selecao encurta, as outras alongam.</summary>
    private void Mover(List<MercadoNoBook> mercados, DateTimeOffset agora)
    {
        var abertos = mercados.Where(m => m.Aberto && m.Mercado.Estado == PriceState.Open).ToList();
        if (abertos.Count == 0)
            return;

        var quantos = _sorte.Next(1, Math.Min(3, abertos.Count) + 1);
        var precos = new List<Price>();
        foreach (var m in abertos.OrderBy(_ => _sorte.Next()).Take(quantos))
        {
            var alvo = _sorte.Next(m.Selecoes.Count);
            var forca = 0.01 + _sorte.NextDouble() * 0.04;
            precos.AddRange(Deslocar(m, alvo, forca, agora));
        }
        if (precos.Count > 0)
            _book.Atualizar(new LoteOdds([], [], [], precos), agora);
    }

    private void Suspender(List<MercadoNoBook> mercados, EstadoJogo e, DateTimeOffset agora)
    {
        var r = _sorte.NextDouble();
        if (e.Tenis is { } t)
        {
            // Tenis: o lance e o bloco de games ate o ponto da partida que o relogio alcancou (ao menos 1).
            var total = t.Games.Count;
            var progresso = Math.Clamp((agora - t.Inicio) / (e.EncerraEm - t.Inicio), 0, 1);
            t.ProximoRevelado = Math.Min(total, Math.Max(t.Revelados + 1, (int)Math.Round(progresso * total)));
            var doBloco = t.Games.Skip(t.Revelados).Take(t.ProximoRevelado - t.Revelados).ToList();
            e.Pendente = doBloco.Count(g => g) >= doBloco.Count(g => !g) ? Evento.GamesMandante : Evento.GamesVisitante;
        }
        else
            e.Pendente = r < 0.25 ? Evento.GolMandante : r < 0.45 ? Evento.GolVisitante : Evento.Escanteio;
        e.ReabreEm = agora + Entre(_op.SuspensaoMinSegundos, _op.SuspensaoMaxSegundos);
        _book.Atualizar(new LoteOdds([], mercados.Select(m => m.Mercado with { Estado = PriceState.Suspended }).ToList(), [], []), agora);
    }

    /// <summary>
    /// Fim de jogo: o jogo vira Finished no book (os mercados fecham e o SSE avisa), sai do book (a lista
    /// nao cresce sem fim; o bilhete guarda os nomes) e o encerrador publica o JogoEncerrado com o placar
    /// dos gols simulados. O lugar dele vai para o proximo agendado.
    /// </summary>
    private void Encerrar(JogoNoBook jogo, EstadoJogo e, DateTimeOffset agora)
    {
        _estados.Remove(jogo.Jogo.Id);
        _encerrados.Add(jogo.Jogo.Id);
        _book.Atualizar(new LoteOdds([jogo.Jogo with { Status = FixtureStatus.Finished }], [], [], []), agora);
        _book.RemoverJogo(jogo.Jogo.Id);
        // Tenis: o placar e a contagem de GAMES da partida inteira, com os sets (quem venceu). Desistencia:
        // os games ate ali, os sets completos e quem avanca.
        _aoEncerrar?.Invoke(e.Tenis is { } t
            ? new JogoEncerrado(jogo.Jogo.Id, t.GamesCasa, t.GamesFora,
                t.Avanca is null ? StatusEncerramento.Encerrado : StatusEncerramento.Desistencia, EncerradoEm: agora,
                SetsCasa: t.SetsCasa, SetsFora: t.SetsFora, VencedorDesistencia: t.Avanca)
            : new JogoEncerrado(jogo.Jogo.Id, e.GolsCasa, e.GolsFora, StatusEncerramento.Encerrado, EncerradoEm: agora));
    }

    /// <summary>Reabre os mercados com as odds deslocadas pelo evento, no mesmo lote (um delta so).</summary>
    private void Reabrir(JogoNoBook jogo, List<MercadoNoBook> mercados, EstadoJogo e, DateTimeOffset agora)
    {
        if (e.Pendente == Evento.GolMandante) e.GolsCasa++;
        if (e.Pendente == Evento.GolVisitante) e.GolsFora++;
        if (e.Tenis is { } t)
        {
            t.Revelados = Math.Max(t.Revelados, t.ProximoRevelado);
            e.GolsCasa = t.Games.Take(t.Revelados).Count(g => g);
            e.GolsFora = t.Revelados - e.GolsCasa;
        }
        var precos = new List<Price>();
        foreach (var m in mercados)
        {
            var (alvo, forca) = Deslocamento(m, e.Pendente);
            if (alvo >= 0)
                precos.AddRange(Deslocar(m, alvo, forca, agora));
        }

        _book.Atualizar(new LoteOdds([], mercados.Select(m => m.Mercado with { Estado = PriceState.Open }).ToList(), [], precos), agora);
        e.ReabreEm = null;
        e.Pendente = null;
        e.ProximoMovimento = agora + Entre(_op.MovimentoMinSegundos, _op.MovimentoMaxSegundos);
        e.ProximoEvento = agora + Entre(_op.EventoMinSegundos, _op.EventoMaxSegundos);
    }

    /// <summary>
    /// Para onde o evento empurra cada mercado. Gol: no 1x2 quem marcou encurta forte; nos totais e na
    /// faixa o "mais gols" encurta; ambas marcam, o "sim". Escanteio: um tranco pequeno numa selecao qualquer.
    /// </summary>
    private (int Alvo, double Forca) Deslocamento(MercadoNoBook m, Evento? evento)
    {
        var forte = 0.10 + _sorte.NextDouble() * 0.10;
        int Indice(string sufixo) => m.Selecoes.ToList().FindIndex(s => s.Selecao.Id.Value.EndsWith(":" + sufixo, StringComparison.Ordinal));

        if (evento is Evento.GamesMandante or Evento.GamesVisitante)
        {
            // Tenis: quem levou o bloco de games encurta no vencedor e no handicap de games.
            var tipo = m.Mercado.Tipo;
            if (tipo == TheOddsApiMapeador.TipoVencedorTenis || tipo.StartsWith("handicap_games_", StringComparison.Ordinal))
                return (Indice(evento == Evento.GamesMandante ? "casa" : "fora"), forte);
        }
        if (evento is Evento.GolMandante or Evento.GolVisitante)
        {
            var tipo = m.Mercado.Tipo;
            if (tipo == "1x2" || tipo.StartsWith("handicap_", StringComparison.Ordinal))
                return (Indice(evento == Evento.GolMandante ? "casa" : "fora"), forte);
            if (tipo.StartsWith("total_gols", StringComparison.Ordinal))
                return (Indice("mais"), forte);
            if (tipo == "ambas_marcam")
                return (Indice("sim"), forte / 2);
            if (tipo == "faixa_gols")
                return (m.Selecoes.Count - 1, forte / 2);
        }
        return (_sorte.Next(m.Selecoes.Count), 0.01 + _sorte.NextDouble() * 0.04);
    }

    /// <summary>
    /// A selecao alvo ganha `forca` (fracao) de probabilidade implicita e as outras perdem na proporcao,
    /// com a soma das probabilidades (a margem) mantida. Versao +1 em todo preco que mudou.
    /// </summary>
    public static IReadOnlyList<Price> Deslocar(MercadoNoBook m, int alvo, double forca, DateTimeOffset agora)
    {
        var atuais = m.Selecoes.Select(s => s.Preco).ToList();
        if (alvo < 0 || alvo >= atuais.Count || atuais.Any(p => p is null || p.Odd <= 1m))
            return [];

        var probs = atuais.Select(p => 1.0 / (double)p!.Odd).ToArray();
        var soma = probs.Sum();
        // O alvo nao pode passar de 1/1.01 nem tirar tudo das outras.
        var teto = Math.Min(1.0 / (double)OddMinima, soma - 0.02 * (probs.Length - 1));
        var novo = Math.Min(probs[alvo] * (1 + forca), teto);
        if (novo <= probs[alvo])
            return [];
        var escala = (soma - novo) / (soma - probs[alvo]);

        var resultado = new List<Price>();
        for (var i = 0; i < probs.Length; i++)
        {
            var p = i == alvo ? novo : probs[i] * escala;
            var odd = Math.Max(OddMinima, Math.Round((decimal)(1.0 / p), 2, MidpointRounding.AwayFromZero));
            var atual = atuais[i]!;
            if (odd != atual.Odd)
                resultado.Add(atual with { Odd = odd, Estado = PriceState.Open, Version = atual.Version + 1, AsOf = agora });
        }
        return resultado;
    }

    private TimeSpan Entre(double min, double max)
        => TimeSpan.FromSeconds(min + _sorte.NextDouble() * Math.Max(0, max - min));
}

/// <summary>
/// Hosted service do simulador ao vivo (com o encerrador: o fim de jogo vai para a FonteResultados). INVARIANTE: so e registrado quando Feed:Fonte=simulado (e
/// Feed:SimularAoVivo=true); com feed real ele nao existe, entao nunca escreve no book junto com dado real.
/// </summary>
public sealed class SimuladorAoVivo : BackgroundService
{
    private readonly MotorAoVivo _motor;
    private readonly TimeProvider _relogio;
    private readonly TimeSpan _passo;
    private readonly ILogger<SimuladorAoVivo> _log;

    public SimuladorAoVivo(
        PriceBook book, TimeProvider relogio, IOptions<SimuladorAoVivoOpcoes> opcoes, FonteResultados resultados, ILogger<SimuladorAoVivo> log,
        IOptions<FeedTenisOpcoes>? tenis = null)
    {
        // Feed:Tenis:Habilitado tambem liga o jogo de tenis simulado.
        if (tenis?.Value.Habilitado == true)
            opcoes.Value.Tenis = true;
        _motor = new MotorAoVivo(book, new Random(), opcoes.Value, resultados.Publicar);
        _relogio = relogio;
        _passo = TimeSpan.FromSeconds(Math.Max(0.2, opcoes.Value.PassoSegundos));
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _log.LogInformation("Simulador ao vivo ligado (feed simulado)");
        using var timer = new PeriodicTimer(_passo, _relogio);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    _motor.Passo(_relogio.GetUtcNow());
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Falha no passo do simulador ao vivo");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
