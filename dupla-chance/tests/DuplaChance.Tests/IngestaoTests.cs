using DuplaChance.Ingestao;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// Semana 4: price book + porta real de odds, semeados pelo feed simulado.
public sealed class IngestaoTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Agora = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly PriceBook _book = new();
    private readonly PriceBookOddsPort _porta;
    private readonly AtualizadorPrecos _atualizador;

    public IngestaoTests()
    {
        var relogio = new RelogioFixo(Agora);
        _porta = new PriceBookOddsPort(_book);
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
    public void Preco_inexistente_e_indisponivel()
    {
        _porta.ObterPrecoAtual(new SelectionId("fla-cor:1x2:nao-existe")).Should().BeNull();
    }

    [Fact]
    public void ObterVinculo_devolve_o_mercado_e_o_jogo_reais_da_selecao()
    {
        var v = _porta.ObterVinculo(new SelectionId("pal-sao:ambas_marcam:nao"));

        v.Should().Be(new SelectionLink(
            new SelectionId("pal-sao:ambas_marcam:nao"), new MarketId("pal-sao:ambas_marcam"), new FixtureId("pal-sao")));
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
    public void Feed_simulado_semeia_tres_jogos_com_tres_mercados_e_todos_os_precos()
    {
        var jogos = _book.Listar();

        jogos.Should().HaveCount(3);
        jogos.Should().AllSatisfy(j =>
        {
            j.Mercados.Should().HaveCount(3);
            j.Mercados.Should().AllSatisfy(m =>
            {
                m.Aberto.Should().BeTrue();
                m.Selecoes.Should().AllSatisfy(s => s.Preco.Should().NotBeNull());
            });
        });
        _book.Contagem().Should().Be((3, 9, 21)); // 3 jogos x (3 + 2 + 2) selecoes
    }

    [Fact]
    public async Task Refazer_o_seed_nao_muda_o_book()
    {
        var antes = _porta.ObterPrecoAtual(new SelectionId("pal-sao:1x2:fora"));

        var r = await _atualizador.AtualizarPrecosAsync();

        r.PrecosAplicados.Should().Be(21);
        _porta.ObterPrecoAtual(new SelectionId("pal-sao:1x2:fora")).Should().Be(antes);
        _book.Contagem().Should().Be((3, 9, 21));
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
}
