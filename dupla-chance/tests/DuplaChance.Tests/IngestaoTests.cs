using DuplaChance.Ingestao;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// Semana 4: price book + porta real de odds, semeados pelo feed simulado.
public sealed class IngestaoTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Agora = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly PriceBook _book;
    private readonly PriceBookOddsPort _porta;
    private readonly AtualizadorPrecos _atualizador;

    public IngestaoTests()
    {
        var relogio = new RelogioFixo(Agora);
        _book = new PriceBook(relogio);
        _porta = new PriceBookOddsPort(_book, new AjusteOddsFixo());
        _atualizador = new AtualizadorPrecos(new FeedSimulado(relogio), _book, relogio);
    }

    public async Task InitializeAsync() => await _atualizador.AtualizarPrecosAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public void ObterPrecoAtual_devolve_o_preco_semeado()
    {
        var preco = _porta.ObterPrecoAtual(new SelectionId("fla-cor:1x2:casa"));

        preco.Should().NotBeNull();
        preco!.Odd.Should().Be(1.85m);
        preco.Estado.Should().Be(PriceState.Open);
        preco.Version.Should().Be(1);
        preco.AsOf.Should().Be(Agora);
    }

    [Fact]
    public async Task Jogo_encerrado_sai_do_book_e_a_atualizacao_do_feed_nao_o_traz_de_volta()
    {
        var mudancas = new List<MudancasBook>();
        _book.Mudou += mudancas.Add;

        _book.RemoverJogo(new FixtureId("fla-cor")).Should().BeTrue();
        _book.RemoverJogo(new FixtureId("fla-cor")).Should().BeFalse();
        mudancas.Should().ContainSingle();

        await _atualizador.AtualizarPrecosAsync(); // o feed simulado manda todos os jogos de novo

        _book.Listar().Should().NotContain(j => j.Jogo.Id.Value == "fla-cor");
        _porta.ObterVinculo(new SelectionId("fla-cor:1x2:casa")).Should().BeNull();
        _porta.ObterPrecoAtual(new SelectionId("fla-cor:1x2:casa")).Should().BeNull();
        _book.Listar().Should().Contain(j => j.Jogo.Id.Value == "pal-sao"); // os outros seguem
    }

    [Fact]
    public void Preco_inexistente_e_indisponivel()
    {
        _porta.ObterPrecoAtual(new SelectionId("fla-cor:1x2:nao-existe")).Should().BeNull();
    }

    [Fact]
    public void ObterVinculo_devolve_o_mercado_e_o_jogo_reais_da_selecao()
    {
        var v = _porta.ObterVinculo(new SelectionId("pal-sao:ambas_marcam:nao"));

        v.Should().Be(new SelectionLink(
            new SelectionId("pal-sao:ambas_marcam:nao"), new MarketId("pal-sao:ambas_marcam"), new FixtureId("pal-sao"),
            InicioJogo: new DateTimeOffset(2026, 11, 22, 19, 0, 0, TimeSpan.Zero), // 2 dias depois, 16h de Brasilia
            Mandante: v!.Mandante, Visitante: v.Visitante, Competicao: v.Competicao,
            NomeMercado: v.NomeMercado, RotuloSelecao: v.RotuloSelecao));
        v.Mandante.Should().NotBeNullOrWhiteSpace();
        v.Visitante.Should().NotBeNullOrWhiteSpace();
        v.Competicao.Should().NotBeNullOrWhiteSpace();
        v.NomeMercado.Should().NotBeNullOrWhiteSpace();
        v.RotuloSelecao.Should().NotBeNullOrWhiteSpace();
        _porta.ObterVinculo(new SelectionId("nao-existe")).Should().BeNull();
    }

    [Fact]
    public void MercadoAberto_reflete_o_estado_semeado()
    {
        _porta.MercadoAberto(new MarketId("fla-cor:1x2")).Should().BeTrue();
        _porta.MercadoAberto(new MarketId("pal-sao:ambas_marcam")).Should().BeTrue();
        _porta.MercadoAberto(new MarketId("gre-int:total_gols_2.5")).Should().BeTrue();

        // Mercado que nao esta no book esta fechado (na duvida, recusa).
        _porta.MercadoAberto(new MarketId("fla-cor:escanteios")).Should().BeFalse();
    }

    [Fact]
    public void Feed_simulado_semeia_oito_jogos_com_sete_mercados_e_todos_os_precos()
    {
        var jogos = _book.Listar();

        jogos.Should().HaveCount(8);
        jogos.Should().AllSatisfy(j =>
        {
            j.Mercados.Should().HaveCount(7);
            j.Mercados.Should().AllSatisfy(m =>
            {
                m.Aberto.Should().BeTrue();
                m.Selecoes.Should().AllSatisfy(s => s.Preco.Should().NotBeNull());
            });
        });
        // 8 jogos x 7 mercados; selecoes por jogo: 1X2 3 + dupla chance 3 + ambas 2 + 3 linhas x 2 + faixa 3 = 17
        _book.Contagem().Should().Be((8, 56, 136));
    }

    [Fact]
    public async Task Refazer_o_seed_nao_muda_o_book()
    {
        var antes = _porta.ObterPrecoAtual(new SelectionId("pal-sao:1x2:fora"));

        var r = await _atualizador.AtualizarPrecosAsync();

        r.PrecosAplicados.Should().Be(136);
        _porta.ObterPrecoAtual(new SelectionId("pal-sao:1x2:fora")).Should().Be(antes);
        _book.Contagem().Should().Be((8, 56, 136));
    }

    [Fact]
    public void Mercado_fechado_no_feed_fecha_o_mercado_e_suspende_os_precos_dele()
    {
        var mercado = new MarketId("fla-cor:1x2");
        _book.Atualizar(new LoteOdds(
            Array.Empty<Fixture>(),
            new[] { new Market(mercado, new FixtureId("fla-cor"), "1x2", "Resultado final", PriceState.Closed) },
            Array.Empty<Selection>(),
            Array.Empty<Price>()), Agora);

        _porta.MercadoAberto(mercado).Should().BeFalse();
        _porta.ObterPrecoAtual(new SelectionId("fla-cor:1x2:casa"))!.Estado.Should().Be(PriceState.Suspended);

        // Os outros mercados do jogo seguem abertos.
        _porta.MercadoAberto(new MarketId("fla-cor:ambas_marcam")).Should().BeTrue();
    }

    [Fact]
    public void Jogo_encerrado_fecha_todos_os_mercados_dele()
    {
        var jogo = _book.Listar().Single(j => j.Jogo.Id.Value == "pal-sao").Jogo;
        _book.Atualizar(new LoteOdds(
            new[] { jogo with { Status = FixtureStatus.Finished } },
            Array.Empty<Market>(), Array.Empty<Selection>(), Array.Empty<Price>()), Agora);

        _porta.MercadoAberto(new MarketId("pal-sao:1x2")).Should().BeFalse();
        _porta.MercadoAberto(new MarketId("pal-sao:ambas_marcam")).Should().BeFalse();
        _porta.MercadoAberto(new MarketId("fla-cor:1x2")).Should().BeTrue();
    }

    [Fact]
    public void Preco_com_versao_mais_antiga_que_a_do_book_e_ignorado()
    {
        var selecao = new SelectionId("fla-cor:1x2:casa");
        Lote(new Price(selecao, 1.80m, PriceState.Open, Version: 5, AsOf: Agora));

        Lote(new Price(selecao, 1.95m, PriceState.Open, Version: 4, AsOf: Agora)).Should().Be(0);

        _porta.ObterPrecoAtual(selecao)!.Odd.Should().Be(1.80m);
    }

    private int Lote(params Price[] precos)
        => _book.Atualizar(new LoteOdds(Array.Empty<Fixture>(), Array.Empty<Market>(), Array.Empty<Selection>(), precos), Agora);

    // --- ordem de listagem: a do feed, nao a alfabetica ---

    [Fact]
    public void Listagem_segue_a_ordem_do_feed_nos_mercados_e_nas_selecoes()
    {
        var flaCor = _book.Listar().Single(j => j.Jogo.Id.Value == "fla-cor");

        flaCor.Mercados.Select(m => m.Mercado.Tipo).Should().Equal(
            "1x2", "dupla_chance", "ambas_marcam", "total_gols_1.5", "total_gols_2.5", "total_gols_3.5", "faixa_gols");
        Rotulos(flaCor, "1x2").Should().Equal("Flamengo", "Empate", "Corinthians");
        Rotulos(flaCor, "ambas_marcam").Should().Equal("Sim", "Não");
        Rotulos(flaCor, "dupla_chance").Should().Equal("Flamengo ou empate", "Flamengo ou Corinthians", "Empate ou Corinthians");
        Rotulos(flaCor, "total_gols_2.5").Should().Equal("Mais de 2.5", "Menos de 2.5");
        Rotulos(flaCor, "faixa_gols").Should().Equal("0 a 1 gol", "2 a 3 gols", "4 gols ou mais");

        static IEnumerable<string> Rotulos(JogoNoBook jogo, string tipo)
            => jogo.Mercados.Single(m => m.Mercado.Tipo == tipo).Selecoes.Select(x => x.Selecao.Rotulo);
    }

    [Fact]
    public void Lote_so_de_precos_nao_reordena_e_item_novo_entra_no_fim()
    {
        var book = new PriceBook(TimeProvider.System);
        var agora = DateTimeOffset.UtcNow;
        var jogo = new Fixture(new FixtureId("j"), "c", "A", "B", agora.AddDays(1), FixtureStatus.Scheduled);
        Market Mercado(string id) => new(new MarketId(id), jogo.Id, id, id, PriceState.Open);
        Selection Selecao(string mercado, string id) => new(new SelectionId($"{mercado}:{id}"), new MarketId(mercado), id);
        Price Preco(string mercado, string id, int versao) => new(new SelectionId($"{mercado}:{id}"), 2m, PriceState.Open, versao, agora);

        // Ordem do feed fora da alfabetica: "z" antes de "a"; "sim" antes de "nao".
        book.Atualizar(new LoteOdds(new[] { jogo }, new[] { Mercado("z"), Mercado("a") },
            new[] { Selecao("z", "sim"), Selecao("z", "nao"), Selecao("a", "um") },
            new[] { Preco("z", "sim", 1), Preco("z", "nao", 1), Preco("a", "um", 1) }), agora);
        // Lote seguinte: o mercado "a" vem primeiro, mais um mercado novo "m".
        book.Atualizar(new LoteOdds(new[] { jogo }, new[] { Mercado("a"), Mercado("z"), Mercado("m") },
            new[] { Selecao("z", "nao"), Selecao("m", "x") },
            new[] { Preco("z", "nao", 2), Preco("m", "x", 1) }), agora);

        var mercados = book.Listar().Single().Mercados;
        mercados.Select(m => m.Mercado.Id.Value).Should().Equal("z", "a", "m");
        mercados[0].Selecoes.Select(x => x.Selecao.Rotulo).Should().Equal("sim", "nao");
    }
}
