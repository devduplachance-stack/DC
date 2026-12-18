using System.Net;
using System.Net.Http.Json;
using DuplaChance.Api;
using DuplaChance.Ingestao;
using DuplaChance.Ingestao.Vitrine;
using DuplaChance.Orquestrador;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DuplaChance.Api.Tests;

// Trilho "Apostas populares": ranking pelo volume recente, fallback do destaque quando ha pouco volume, e retrato em
// memoria (a rota nao consulta o banco; so junta o preco atual do book).
public sealed class ApostasPopularesTests
{
    private sealed class Relogio(DateTimeOffset agora) : TimeProvider
    {
        public DateTimeOffset Agora { get; set; } = agora;
        public override DateTimeOffset GetUtcNow() => Agora;
    }

    private static readonly DateTimeOffset Agora = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private readonly Relogio _relogio = new(Agora);
    private readonly PriceBook _book;
    private readonly ServiceProvider _sp;
    private decimal _teto = 2500m;

    public ApostasPopularesTests()
    {
        _book = new PriceBook(_relogio);
        // j1..j4 amanha (pre-jogo, em ordem de inicio); j5 ja comecou.
        for (var i = 1; i <= 5; i++)
            Jogo($"j{i}", i == 5 ? Agora.AddMinutes(-30) : Agora.AddHours(20 + i), i == 5 ? FixtureStatus.Live : FixtureStatus.Scheduled);

        var nome = Guid.NewGuid().ToString("N");
        _sp = new ServiceCollection()
            .AddDbContext<OrquestradorDbContext>(o => o.UseInMemoryDatabase("pop-" + nome))
            .Configure<OpcoesApostasPopulares>(o => { o.MinimoApostas = 2; o.Maximo = 8; o.JanelaHoras = 24; o.TetoExposicaoSelecao = _teto; })
            .AddSingleton<TimeProvider>(_relogio)
            .AddSingleton(_book)
            .AddSingleton(new CatalogoVitrine(_book, new VitrineOpcoes()))
            .AddSingleton<ApostasPopulares>()
            .BuildServiceProvider();
    }

    private void Jogo(string id, DateTimeOffset inicio, FixtureStatus status)
    {
        var jogo = new FixtureId(id);
        var mercado = new MarketId($"{id}:1x2");
        var odds = new[] { ("casa", 1.80m), ("empate", 3.40m), ("fora", 4.50m) };
        _book.Atualizar(new LoteOdds(
            [new Fixture(jogo, "soccer_epl", $"Casa {id}", $"Fora {id}", inicio, status, Liga: "Premier League")],
            [new Market(mercado, jogo, "1x2", "Resultado final", PriceState.Open)],
            odds.Select(o => new Selection(new SelectionId($"{id}:1x2:{o.Item1}"), mercado, o.Item1)).ToList(),
            odds.Select(o => new Price(new SelectionId($"{id}:1x2:{o.Item1}"), o.Item2, PriceState.Open, 1, Agora)).ToList()), Agora);
    }

    // Cada bilhete: stake 10, premio 20 (liability de 10 por bilhete aberto), salvo valor/odd informados.
    private void Apostar(string selecao, int vezes, DateTimeOffset? quando = null, decimal valor = 10m, decimal odd = 2m)
    {
        using var escopo = _sp.CreateScope();
        var db = escopo.ServiceProvider.GetRequiredService<OrquestradorDbContext>();
        var jogo = selecao.Split(':')[0];
        for (var i = 0; i < vezes; i++)
            db.Bilhetes.Add(new Bilhete(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString(), BetType.Simples, valor, odd, valor * odd,
                false, null, quando ?? Agora.AddHours(-1), [new BilheteSelecao(jogo, $"{jogo}:1x2", selecao, odd, 1)]));
        db.SaveChanges();
    }

    private ApostasPopulares Populares => _sp.GetRequiredService<ApostasPopulares>();

    [Fact]
    public void Monta_pelo_volume_recente_e_completa_com_o_destaque()
    {
        Apostar("j2:1x2:fora", 3);
        Apostar("j3:1x2:casa", 2);
        Apostar("j4:1x2:empate", 1);                       // abaixo do minimo
        Apostar("j5:1x2:casa", 4);                         // jogo ja comecou: fora
        Apostar("j1:1x2:empate", 5, Agora.AddDays(-3));    // fora da janela

        var lista = Populares.Atuais();

        lista.Select(p => (p.Selecao, p.Origem, p.Apostas)).Should().Equal(
            ("j2:1x2:fora", ApostasPopulares.OrigemVolume, (int?)3),
            ("j3:1x2:casa", ApostasPopulares.OrigemVolume, (int?)2),
            ("j1:1x2:casa", ApostasPopulares.OrigemDestaque, (int?)null),
            ("j4:1x2:casa", ApostasPopulares.OrigemDestaque, (int?)null));
        lista[0].Should().BeEquivalentTo(new
        {
            Jogo = "j2", Mercado = "j2:1x2", Rotulo = "fora", NomeMercado = "Resultado final", DescricaoJogo = "Casa j2 x Fora j2",
            Competicao = "Premier League", Odd = 4.50m, Versao = 1L,
        });
    }

    [Fact]
    public void Sem_volume_usa_o_fallback_e_nunca_fica_vazio()
    {
        var lista = Populares.Atuais();

        lista.Should().NotBeEmpty();
        lista.Should().OnlyContain(p => p.Origem == ApostasPopulares.OrigemDestaque && p.Apostas == null);
        lista.Select(p => p.Selecao).Should().Equal("j1:1x2:casa", "j2:1x2:casa", "j3:1x2:casa", "j4:1x2:casa");
    }

    [Fact]
    public void Retrato_em_cache_nao_recalcula_por_request_mas_a_odd_segue_o_book()
    {
        Apostar("j2:1x2:fora", 3);
        for (var i = 0; i < 50; i++) Populares.Atuais();
        Populares.Recalculos.Should().Be(1, "so o primeiro acesso calcula; o resto le da memoria");

        // Aposta nova: so entra no proximo recalculo periodico.
        Apostar("j3:1x2:empate", 5);
        Populares.Atuais()[0].Selecao.Should().Be("j2:1x2:fora");
        // Preco novo no book: a odd e a versao ja saem atualizadas, sem recalcular.
        _book.Atualizar(new LoteOdds([], [], [], [new Price(new SelectionId("j2:1x2:fora"), 4.10m, PriceState.Open, 2, Agora)]), Agora);
        Populares.Atuais()[0].Should().Match<ApostaPopularResposta>(p => p.Odd == 4.10m && p.Versao == 2);
        Populares.Recalculos.Should().Be(1);

        Populares.Recalcular();
        Populares.Atuais()[0].Selecao.Should().Be("j3:1x2:empate");
        Populares.Recalculos.Should().Be(2);
    }

    [Fact]
    public void Selecao_popular_acima_do_teto_de_exposicao_nao_entra_e_dentro_do_teto_entra()
    {
        _teto = 25m;
        Apostar("j2:1x2:fora", 3);   // liability 30 > 25: fora, mesmo sendo a mais apostada
        Apostar("j3:1x2:empate", 2); // liability 20 <= 25: entra

        var lista = Populares.Atuais();

        lista.Should().NotContain(p => p.Selecao == "j2:1x2:fora");
        lista[0].Should().Match<ApostaPopularResposta>(p => p.Selecao == "j3:1x2:empate" && p.Origem == ApostasPopulares.OrigemVolume);
        // j2 ainda aparece pelo fallback: o favorito dele (casa) nao tem exposicao.
        lista.Should().Contain(p => p.Selecao == "j2:1x2:casa" && p.Origem == ApostasPopulares.OrigemDestaque);
    }

    [Fact]
    public void Exatamente_no_teto_entra()
    {
        _teto = 20m;
        Apostar("j3:1x2:empate", 2); // liability 20 = teto

        Populares.Atuais()[0].Selecao.Should().Be("j3:1x2:empate");
    }

    [Fact]
    public void Fallback_respeita_o_teto_e_pula_o_jogo_cujo_favorito_esta_exposto()
    {
        _teto = 500m;
        Apostar("j1:1x2:casa", 1, valor: 600m, odd: 1.80m); // so 1 bilhete (nao e popular), mas liability 480 <= 500
        Apostar("j4:1x2:casa", 1, valor: 1000m, odd: 1.80m); // liability 800 > 500

        var lista = Populares.Atuais();

        lista.Should().OnlyContain(p => p.Origem == ApostasPopulares.OrigemDestaque);
        lista.Select(p => p.Selecao).Should().Equal("j1:1x2:casa", "j2:1x2:casa", "j3:1x2:casa");
        lista.Should().NotContain(p => p.Jogo == "j4", "o favorito de j4 passou do teto e o fallback nao troca por empate/fora");
    }

    [Fact]
    public void Exposicao_entra_no_recalculo_periodico_e_50_leituras_fazem_um_calculo_so()
    {
        _teto = 25m;
        Apostar("j3:1x2:empate", 2);
        for (var i = 0; i < 50; i++) Populares.Atuais().Should().Contain(p => p.Selecao == "j3:1x2:empate");
        Populares.Recalculos.Should().Be(1);

        // Mais exposicao em j3:empate: so sai do trilho no proximo recalculo (nao ha consulta por request).
        Apostar("j3:1x2:empate", 1);
        Populares.Atuais().Should().Contain(p => p.Selecao == "j3:1x2:empate");
        Populares.Recalculos.Should().Be(1);

        Populares.Recalcular();
        Populares.Atuais().Should().NotContain(p => p.Selecao == "j3:1x2:empate");
        Populares.Recalculos.Should().Be(2);
    }

    [Fact]
    public void Exposicao_por_selecao_soma_premio_menos_stake_dos_bilhetes_abertos()
    {
        using var escopo = _sp.CreateScope();
        var db = escopo.ServiceProvider.GetRequiredService<OrquestradorDbContext>();
        var multipla = new Bilhete(Guid.NewGuid(), Guid.NewGuid(), "m", BetType.Multipla, 10m, 6m, 60m, false, null, Agora,
            [new BilheteSelecao("j1", "j1:1x2", "j1:1x2:casa", 2m, 1), new BilheteSelecao("j2", "j2:1x2", "j2:1x2:fora", 3m, 1)]);
        var simples = new Bilhete(Guid.NewGuid(), Guid.NewGuid(), "s", BetType.Simples, 50m, 2m, 100m, false, null, Agora,
            [new BilheteSelecao("j1", "j1:1x2", "j1:1x2:casa", 2m, 1)]);
        var liquidado = new Bilhete(Guid.NewGuid(), Guid.NewGuid(), "l", BetType.Simples, 50m, 2m, 100m, false, null, Agora,
            [new BilheteSelecao("j1", "j1:1x2", "j1:1x2:casa", 2m, 1)]);
        liquidado.MarcarPerdido(Agora);
        db.Bilhetes.AddRange(multipla, simples, liquidado);
        db.SaveChanges();

        var e = ExposicaoAberta.PorSelecao(db);

        e["j1:1x2:casa"].Should().Be(50m + 50m, "multipla (60-10) + simples (100-50); o liquidado nao conta");
        e["j2:1x2:fora"].Should().Be(50m);
        ExposicaoAberta.Totais(db).Should().Be(new TotaisExposicao(2, 60m, 160m));
    }

    [Fact]
    public void Selecao_suspensa_sai_do_trilho_sem_recalcular()
    {
        Apostar("j2:1x2:fora", 3);
        Populares.Atuais()[0].Selecao.Should().Be("j2:1x2:fora");

        _book.Atualizar(new LoteOdds([], [new Market(new MarketId("j2:1x2"), new FixtureId("j2"), "1x2", "Resultado final", PriceState.Suspended)], [], []), Agora);

        Populares.Atuais().Should().NotContain(p => p.Jogo == "j2");
        Populares.Recalculos.Should().Be(1);
    }
}

[Collection(ColecaoApi.Nome)]
public sealed class ApostasPopularesHttpTests(ApiFixture api)
{
    [Fact]
    public async Task Rota_publica_devolve_o_trilho()
    {
        var r = await api.Http().GetAsync("/api/vitrine/populares");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var lista = await r.Content.ReadFromJsonAsync<List<ApostaPopularResposta>>();
        lista.Should().NotBeNullOrEmpty("o feed de dev tem jogos em destaque: o fallback preenche");
        lista!.Should().OnlyContain(p => p.Odd > 1m && p.Versao > 0);
    }
}
