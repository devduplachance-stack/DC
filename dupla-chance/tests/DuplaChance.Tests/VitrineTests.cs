using DuplaChance.Carteira;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.Vitrine;
using DuplaChance.Orquestrador;
using DuplaChance.Risco;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Vitrine: ligas principais (whitelist ordenada) e Odds Turbinadas (promo com boost honrado no aceite).
public sealed class VitrineTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private readonly RelogioFixo _relogio = new(Agora);
    private readonly PriceBook _book;
    private readonly PriceBookOddsPort _odds;
    private readonly CarteiraDbTeste _bancoCarteira = new();
    private readonly OrquestradorDbTeste _bancoBilhetes = new();
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public VitrineTests()
    {
        _book = new PriceBook(_relogio);
        _odds = new PriceBookOddsPort(_book, new AjusteOddsFixo());
        new WalletService(_bancoCarteira.Db).LiberarCredito(_cliente, new Money(10000m), "credito:1");
    }

    public void Dispose()
    {
        _bancoCarteira.Dispose();
        _bancoBilhetes.Dispose();
    }

    // Jogo de futebol: 1x2 (casa/empate/fora), total 2.5 e 1.5 (mais/menos).
    private void Jogo(string id, string sportKey, int horas, decimal casa, decimal empate, decimal fora, decimal mais25 = 1.90m, decimal mais15 = 1.40m)
    {
        var f = new FixtureId(id);
        var inicio = Agora.AddHours(horas);
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        void M(string tipo, params (string Op, decimal Odd)[] ops)
        {
            var mid = new MarketId($"{id}:{tipo}");
            mercados.Add(new Market(mid, f, tipo, tipo, PriceState.Open));
            foreach (var (op, odd) in ops)
            {
                var sid = new SelectionId($"{mid.Value}:{op}");
                selecoes.Add(new Selection(sid, mid, $"{id} {op}"));
                precos.Add(new Price(sid, odd, PriceState.Open, 7, Agora));
            }
        }
        M("1x2", ("casa", casa), ("empate", empate), ("fora", fora));
        M("total_gols_2.5", ("mais", mais25), ("menos", 1.90m));
        M("total_gols_1.5", ("mais", mais15), ("menos", 2.80m));
        _book.Atualizar(new LoteOdds([new Fixture(f, $"odds-api-io:{sportKey}", $"Casa {id}", $"Fora {id}", inicio, FixtureStatus.Scheduled)],
            mercados, selecoes, precos), Agora);
    }

    private MontadorTurbinadas Montador(decimal fator = 1.15m, VitrineOpcoes? o = null)
    {
        o ??= new VitrineOpcoes();
        o.FatorOddTurbinada = fator;
        return new MontadorTurbinadas(_book, _odds, _relogio, o, new TetosTurbinada(500m, 1000m, 50000m));
    }

    // ---------- ligas principais ----------

    [Fact]
    public void Whitelist_ordenada_por_sport_key_com_prefixo_para_o_tenis()
    {
        var o = new VitrineOpcoes();
        o.LigasEfetivas().Take(9).Should().Equal("soccer_epl", "soccer_spain_la_liga", "soccer_italy_serie_a", "soccer_germany_bundesliga",
            "soccer_france_ligue_one", "soccer_uefa_champs_league", "soccer_uefa_europa_league", "soccer_brazil_campeonato",
            "soccer_conmebol_copa_libertadores");
        o.Posicao("soccer_epl").Should().Be(0);
        o.Posicao("basketball_nba").Should().BeLessThan(o.Posicao("americanfootball_nfl")!.Value);
        o.Posicao("tennis_atp_wimbledon").Should().NotBeNull();
        o.Posicao("tennis_atp_aus_open_singles").Should().NotBeNull("The Odds API");
        o.Posicao("tennis_atp_paris_masters").Should().NotBeNull();
        o.Posicao("tennis_atp_dubai").Should().BeNull("ATP 500 nao e Masters");
        o.Posicao("soccer_efl_champ").Should().BeNull();
        o.Posicao("soccer_uefa_europa_conference_league").Should().BeNull();

        var conf = new VitrineOpcoes { LigasPrincipais = ["soccer_brazil_campeonato", "soccer_epl"] };
        conf.Posicao("soccer_brazil_campeonato").Should().Be(0);
        conf.Posicao("soccer_spain_la_liga").Should().BeNull();
    }

    // ---------- odds turbinadas ----------

    [Fact]
    public void Turbinadas_so_de_ligas_principais_ativas_e_na_ordem_da_whitelist()
    {
        Jogo("cha", "soccer_efl_champ", 2, 1.50m, 4.00m, 6.00m);        // fora da whitelist
        Jogo("ger", "soccer_germany_bundesliga", 3, 1.60m, 4.00m, 5.00m);
        Jogo("epl", "soccer_epl", 5, 1.80m, 3.60m, 4.20m);
        Jogo("bra", "soccer_brazil_campeonato", 1, 2.10m, 3.20m, 3.40m);
        Jogo("ini", "soccer_epl", -1, 1.40m, 4.50m, 7.00m);              // ja comecou

        var ofertas = Montador().Vigentes();
        ofertas.Select(o => o.Titulo).Should().Equal("Favorito turbinado", "Gols turbinados", "Combo de favoritos", "Gols em série");
        ofertas.SelectMany(o => o.Pernas).Select(p => p.Jogo.Value).Should().OnlyContain(j => j == "epl" || j == "ger" || j == "bra");
        // Jogo mais marcante = 1o da whitelist (Premier League), mesmo comecando depois.
        ofertas[0].Pernas.Single().Selecao.Value.Should().Be("epl:1x2:casa");
        ofertas[1].Pernas.Single().Jogo.Value.Should().Be("ger", "o Over vai para outro jogo");
        ofertas[2].Pernas.Select(p => p.Jogo.Value).Should().Equal("epl", "ger", "bra");
        // Deterministico: mesmo book, mesmas ofertas (ids).
        Montador().Vigentes().Select(o => o.Id).Should().Equal(ofertas.Select(o => o.Id));
    }

    [Fact]
    public void Sem_liga_principal_ativa_nao_ha_turbinada()
    {
        Jogo("cha", "soccer_efl_champ", 2, 1.50m, 4.00m, 6.00m);
        Montador().Vigentes().Should().BeEmpty();
        Jogo("epl", "soccer_epl", 2, 1.80m, 3.60m, 4.20m);
        Montador(fator: 1m).Vigentes().Should().BeEmpty("fator <= 1 desliga a promo");
    }

    [Fact]
    public void Odd_turbinada_e_a_ofertada_vezes_o_fator()
    {
        Jogo("epl", "soccer_epl", 2, 1.80m, 3.60m, 4.20m);
        Jogo("ger", "soccer_germany_bundesliga", 3, 1.60m, 4.00m, 5.00m);
        Jogo("ita", "soccer_italy_serie_a", 4, 2.00m, 3.30m, 3.80m);
        var ofertas = Montador().Vigentes();

        var simples = ofertas.Single(o => o.Titulo == "Favorito turbinado");
        simples.OddOriginal.Should().Be(1.80m);
        simples.OddTurbinada.Should().Be(2.07m); // 1.80 x 1.15
        simples.ValorMaximo.Should().Be(Math.Floor(50000m / 2.07m * 100m) / 100m);

        var combo = ofertas.Single(o => o.Titulo == "Combo de favoritos");
        combo.OddOriginal.Should().Be(1.80m * 1.60m * 2.00m);
        combo.OddTurbinada.Should().BeGreaterThan(combo.OddOriginal).And.BeLessThanOrEqualTo(combo.OddOriginal * 1.15m);
        combo.OddTurbinada.Should().BeApproximately(combo.OddOriginal * 1.15m, 0.05m, "a ultima perna fecha o alvo; perde no maximo 1 centavo x produto das demais");
        combo.Pernas.Should().OnlyContain(p => p.OddTurbinada > p.OddOriginal);
    }

    [Fact]
    public void Respeita_os_tetos_clampando_por_selecao_e_combinada()
    {
        // Favorito a 450: 450 x 1.15 = 517,5 > 500 (por selecao) -> 500.
        Jogo("epl", "soccer_epl", 2, 450m, 600m, 700m, mais25: 1.90m, mais15: 30m);
        // Combo: 450 x 2.00 = 900; x 1.15 = 1035 > 1000 (combinada) -> clampada ate 1000.
        Jogo("ger", "soccer_germany_bundesliga", 3, 2.00m, 3.50m, 4.00m, mais15: 40m);
        var ofertas = Montador().Vigentes();

        var simples = ofertas.Single(o => o.Titulo == "Favorito turbinado");
        simples.OddTurbinada.Should().Be(500m);
        simples.ValorMaximo.Should().Be(100m);
        var combo = ofertas.Single(o => o.Titulo == "Combo de favoritos");
        combo.OddTurbinada.Should().BeLessThanOrEqualTo(1000m).And.BeGreaterThan(900m);
        combo.Pernas.Should().OnlyContain(p => p.OddTurbinada <= 500m);
        // Gols em serie: 30 x 40 = 1200 >= 1000 -> nao sai (nao ha espaco para turbinar dentro do teto).
        ofertas.Should().NotContain(o => o.Titulo == "Gols em série");
    }

    // ---------- aceite ----------

    private BetAcceptanceService Aceite(ITurbinadasPort? turbinadas) => new(
        _bancoBilhetes.NovoContexto(), new ContaConsulta(_bancoCarteira.NovoContexto()), _odds,
        new RiskEvaluator(Options.Create(new ParametrosRisco())), new WalletService(_bancoCarteira.NovoContexto()), _relogio,
        turbinadas: turbinadas);

    private PlacementResult Apostar(ITurbinadasPort? porta, OfertaTurbinada oferta, string? id, decimal valor = 10m,
        Func<PernaTurbinada, decimal>? odd = null, params BetSelectionInput[] extras)
    {
        var selecoes = oferta.Pernas.Select(p => new BetSelectionInput(p.Jogo, p.Mercado, p.Selecao, (odd ?? (x => x.OddTurbinada))(p), p.Versao))
            .Concat(extras).ToList();
        return Aceite(porta).Apostar(new BetSlipInput(_cliente, selecoes.Count == 1 ? BetType.Simples : BetType.Multipla, selecoes,
            new Money(valor), $"req-{Guid.NewGuid():N}", Turbinada: id));
    }

    [Fact]
    public void O_aceite_honra_a_odd_turbinada_da_oferta_vigente()
    {
        Jogo("epl", "soccer_epl", 2, 1.80m, 3.60m, 4.20m);
        Jogo("ger", "soccer_germany_bundesliga", 3, 1.60m, 4.00m, 5.00m);
        var porta = Montador();
        var combo = porta.Vigentes().Single(o => o.Titulo == "Combo de favoritos");

        var r = Apostar(porta, combo, combo.Id, valor: 10m);
        r.Status.Should().Be(PlacementStatus.Aceita, r.Motivo);
        var bilhete = _bancoBilhetes.NovoContexto().Bilhetes.Include(b => b.Selecoes).Single();
        bilhete.OddTotal.Should().Be(combo.OddTurbinada, "a casa honra a turbinada; nao re-cota para baixo");
        bilhete.Selecoes.Select(s => s.Odd).Should().BeEquivalentTo(combo.Pernas.Select(p => p.OddTurbinada));
        bilhete.PremioPotencial.Should().Be(Math.Round(10m * combo.OddTurbinada, 2, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public void Sem_a_oferta_vigente_ou_com_outras_pernas_nao_ha_boost()
    {
        Jogo("epl", "soccer_epl", 2, 1.80m, 3.60m, 4.20m);
        Jogo("ger", "soccer_germany_bundesliga", 3, 1.60m, 4.00m, 5.00m);
        var porta = Montador();
        var simples = porta.Vigentes().Single(o => o.Titulo == "Favorito turbinado");

        // Odd turbinada sem o id da oferta: a odd normal e outra -> "odd mudou".
        Apostar(porta, simples, null).Motivo.Should().Be("odd mudou");
        // Id desconhecido (o preco mexeu e a oferta virou outra): "odd mudou".
        Apostar(porta, simples, "tb-velha").Motivo.Should().Be("odd mudou");
        // Pernas a mais: nao confere.
        var extra = new BetSelectionInput(new FixtureId("ger"), new MarketId("ger:1x2"), new SelectionId("ger:1x2:casa"), 1.60m, 7);
        Apostar(porta, simples, simples.Id, extras: extra).Motivo.Should().Be(BetAcceptanceService.MotivoTurbinadaNaoConfere);
        // Viu a odd ORIGINAL com o id da turbinada: tambem recusa (a tela mostra a turbinada).
        Apostar(porta, simples, simples.Id, odd: p => p.OddOriginal).Motivo.Should().Be("odd mudou");

        // O preco muda: a oferta antiga deixa de valer.
        _book.Atualizar(new LoteOdds([], [], [], [new Price(new SelectionId("epl:1x2:casa"), 1.75m, PriceState.Open, 8, Agora)]), Agora);
        Apostar(porta, simples, simples.Id).Motivo.Should().Be("odd mudou");
        porta.Vigentes().Single(o => o.Titulo == "Favorito turbinado").Id.Should().NotBe(simples.Id);
    }

    [Fact]
    public void O_aceite_respeita_o_teto_de_pagamento_da_turbinada()
    {
        Jogo("epl", "soccer_epl", 2, 450m, 600m, 700m);
        var porta = Montador();
        var simples = porta.Vigentes().Single(o => o.Titulo == "Favorito turbinado");
        simples.OddTurbinada.Should().Be(500m);
        Apostar(porta, simples, simples.Id, valor: 100m).Status.Should().NotBe(PlacementStatus.Recusada, "100 x 500 = 50000 cabe no teto");
        var acima = Apostar(porta, simples, simples.Id, valor: 101m);
        acima.Status.Should().Be(PlacementStatus.Recusada);
        acima.Motivo.Should().Contain("teto de pagamento");
    }
}
