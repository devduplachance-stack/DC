using DuplaChance.Ingestao;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

/// <summary>Deltas do price book (PriceBook.Mudou) e o barramento do SSE (BarramentoPrecos).</summary>
public sealed class TempoRealPrecosTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private readonly RelogioFixo _relogio = new(Agora);
    private readonly PriceBook _book;
    private readonly List<MudancasBook> _deltas = new();

    private static readonly FixtureId Jogo = new("j1");
    private static readonly MarketId M1x2 = new("j1:1x2");
    private static readonly SelectionId Casa = new("j1:1x2:casa");
    private static readonly SelectionId Fora = new("j1:1x2:fora");

    public TempoRealPrecosTests()
    {
        _book = new PriceBook(_relogio);
        _book.Atualizar(Lote(1.85m, 4.50m), Agora);
        _book.Mudou += _deltas.Add; // depois da carga inicial: so os deltas do teste
    }

    private static Fixture JogoFixture(DateTimeOffset inicio) => new(Jogo, "c", "A", "B", inicio, FixtureStatus.Scheduled);

    private static LoteOdds Lote(decimal casa, decimal fora, long versao = 1, PriceState mercado = PriceState.Open, DateTimeOffset? inicio = null)
        => new(
            [JogoFixture(inicio ?? Agora.AddHours(2))],
            [new Market(M1x2, Jogo, "1x2", "Resultado final", mercado)],
            [new Selection(Casa, M1x2, "A"), new Selection(Fora, M1x2, "B")],
            [new Price(Casa, casa, PriceState.Open, versao, Agora), new Price(Fora, fora, PriceState.Open, versao, Agora)]);

    // ---------- PriceBook: delta ----------

    [Fact]
    public void Odd_que_muda_gera_delta_so_da_selecao_que_mudou()
    {
        _book.Atualizar(Lote(1.90m, 4.50m, versao: 2), Agora);

        var d = _deltas.Should().ContainSingle().Subject;
        d.Mercados.Should().BeEmpty();
        d.CatalogoMudou.Should().BeFalse();
        // A versao das duas mudou (2): as duas saem; a odd da casa e a nova.
        d.Selecoes.Should().HaveCount(2);
        d.Selecoes.Single(s => s.Selecao == Casa).Preco!.Odd.Should().Be(1.90m);
        d.Selecoes.Single(s => s.Selecao == Casa).Mercado.Should().Be(M1x2);
    }

    [Fact]
    public void Lote_igual_nao_gera_delta()
    {
        _book.Atualizar(Lote(1.85m, 4.50m), Agora);

        _deltas.Should().BeEmpty();
    }

    [Fact]
    public void Preco_atrasado_ignorado_nao_gera_delta()
    {
        _book.Atualizar(Lote(1.90m, 4.60m, versao: 5), Agora);
        _deltas.Clear();

        _book.Atualizar(Lote(1.70m, 4.00m, versao: 4), Agora);

        _deltas.Should().BeEmpty();
    }

    [Fact]
    public void Mercado_suspenso_e_reaberto_gera_delta_de_mercado()
    {
        _book.Atualizar(Lote(1.85m, 4.50m, mercado: PriceState.Suspended), Agora);
        _book.Atualizar(Lote(1.85m, 4.50m), Agora);

        _deltas.Select(d => d.Mercados.Single()).Should().Equal(
            new MudancaMercado(M1x2, Jogo, false), new MudancaMercado(M1x2, Jogo, true));
        _deltas.Should().OnlyContain(d => d.Selecoes.Count == 0);
    }

    [Fact]
    public void Jogo_que_comeca_fecha_o_mercado_pelo_relogio_uma_vez()
    {
        _relogio.Agora = Agora.AddHours(3);

        _book.VerificarRelogio();
        _book.VerificarRelogio();

        _deltas.Should().ContainSingle().Which.Mercados.Should().Equal(new MudancaMercado(M1x2, Jogo, false));
    }

    [Fact]
    public void Jogo_novo_marca_catalogo_mudou()
    {
        var outro = new FixtureId("j2");
        var m = new MarketId("j2:1x2");
        _book.Atualizar(new LoteOdds(
            [new Fixture(outro, "c", "C", "D", Agora.AddHours(2), FixtureStatus.Scheduled)],
            [new Market(m, outro, "1x2", "Resultado final", PriceState.Open)],
            [new Selection(new SelectionId("j2:1x2:casa"), m, "C")],
            [new Price(new SelectionId("j2:1x2:casa"), 2m, PriceState.Open, 1, Agora)]), Agora);

        var d = _deltas.Should().ContainSingle().Subject;
        d.CatalogoMudou.Should().BeTrue();
        d.Mercados.Should().Equal(new MudancaMercado(m, outro, true)); // mercado novo, aberto
    }

    [Fact]
    public void Substituir_por_outro_book_marca_catalogo_mudou()
    {
        _book.Substituir(new LoteOdds([], [], [], []), Agora);

        var d = _deltas.Should().ContainSingle().Subject;
        d.CatalogoMudou.Should().BeTrue();
        d.Mercados.Should().BeEmpty(); // o mercado saiu: vai pela recarga, nao como "fechado"
    }

    [Fact]
    public void ReemitirPrecos_manda_todos_os_precos_sem_mudar_o_book()
    {
        _book.ReemitirPrecos();

        var d = _deltas.Should().ContainSingle().Subject;
        d.Reemissao.Should().BeTrue();
        d.Selecoes.Select(s => s.Selecao).Should().BeEquivalentTo([Casa, Fora]);
    }

    // ---------- Barramento ----------

    private (BarramentoPrecos Barramento, AjusteOddsFixo Ajuste) Barramento()
    {
        var ajuste = new AjusteOddsFixo();
        return (new BarramentoPrecos(_book, new PriceBookOddsPort(_book, ajuste), ajuste), ajuste);
    }

    private static List<EventoPreco> Ler(BarramentoPrecos.Assinatura a)
    {
        var r = new List<EventoPreco>();
        while (a.Leitor.TryRead(out var e)) r.Add(e);
        return r;
    }

    [Fact]
    public void Cada_mudanca_vira_um_evento_com_a_odd_ofertada_para_todos_os_assinantes()
    {
        var (barramento, ajuste) = Barramento();
        ajuste.Fator = 10m; // sem assinantes ainda; o evento de reemissao nao chega a ninguem
        using var a = barramento.Assinar();
        using var b = barramento.Assinar();

        _book.Atualizar(Lote(1.85m, 4.50m, mercado: PriceState.Suspended), Agora);
        _book.Atualizar(Lote(2.00m, 4.50m, versao: 2), Agora);

        var eventos = Ler(a);
        eventos.Select(e => e.Tipo).Should().Equal("mercado", "mercado", "selecao", "selecao");
        eventos[0].Dados.Should().Be(new EventoMercadoResposta("j1:1x2", "j1", false));
        eventos[1].Dados.Should().Be(new EventoMercadoResposta("j1:1x2", "j1", true));
        // Odd OFERTADA: 2.00 x 1.10 = 2.20 (igual a /api/ingestao/precos e ao aceite).
        eventos.Select(e => e.Dados).Should().ContainEquivalentOf(
            new EventoSelecaoResposta("j1:1x2:casa", "j1:1x2", "j1", 2.20m, "Open", 2));
        eventos.Select(e => e.Seq).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        eventos.Should().OnlyContain(e => e.Id == $"{barramento.Epoca}-{e.Seq}");
        Ler(b).Select(e => e.Id).Should().Equal(eventos.Select(e => e.Id));
    }

    [Fact]
    public void Mudar_o_fator_reemite_todas_as_odds_ofertadas()
    {
        var (barramento, ajuste) = Barramento();
        _ = ajuste.Ajustar(2m);
        using var a = barramento.Assinar();

        ajuste.Fator = -10m;

        Ler(a).Select(e => ((EventoSelecaoResposta)e.Dados).Odd).Should().BeEquivalentTo([1.66m, 4.05m]);
    }

    [Fact]
    public void Catalogo_mudou_vira_evento_catalogo_depois_dos_deltas()
    {
        var (barramento, _) = Barramento();
        using var a = barramento.Assinar();

        _book.Substituir(Lote(1.85m, 4.50m) with { Jogos = [], Mercados = [], Selecoes = [], Precos = [] }, Agora);

        Ler(a).Select(e => e.Tipo).Should().Equal("catalogo");
    }

    [Fact]
    public void Dispose_tira_o_assinante()
    {
        var (barramento, _) = Barramento();
        var a = barramento.Assinar();
        barramento.Assinantes.Should().Be(1);

        a.Dispose();

        barramento.Assinantes.Should().Be(0);
        a.Leitor.Completion.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void Reconexao_com_Last_Event_ID_repete_so_o_que_perdeu()
    {
        var (barramento, _) = Barramento();
        using var primeira = barramento.Assinar();
        _book.Atualizar(Lote(1.90m, 4.50m, versao: 2), Agora);
        var vistos = Ler(primeira);
        var ultimo = vistos[0].Id; // viu so o primeiro evento e caiu
        _book.Atualizar(Lote(1.95m, 4.50m, versao: 3), Agora);

        using var segunda = barramento.Assinar(ultimo);

        Ler(segunda).Select(e => e.Seq).Should().Equal(Enumerable.Range((int)vistos[0].Seq + 1, 3).Select(i => (long)i));
    }

    [Fact]
    public void Reconexao_com_id_em_dia_nao_repete_nada()
    {
        var (barramento, _) = Barramento();
        using var primeira = barramento.Assinar();
        _book.Atualizar(Lote(1.90m, 4.50m, versao: 2), Agora);
        var ultimo = Ler(primeira).Last().Id;

        using var segunda = barramento.Assinar(ultimo);

        Ler(segunda).Should().BeEmpty();
    }

    [Theory]
    [InlineData("outraepoca-3")]
    [InlineData("lixo")]
    public void Last_Event_ID_de_outra_epoca_ou_invalido_pede_recarregar(string id)
    {
        var (barramento, _) = Barramento();

        using var a = barramento.Assinar(id);

        Ler(a).Select(e => e.Tipo).Should().Equal("recarregar");
    }

    [Fact]
    public void Last_Event_ID_que_ja_saiu_do_historico_pede_recarregar()
    {
        var (barramento, _) = Barramento();
        var antigo = $"{barramento.Epoca}-1";
        for (var v = 2; v < BarramentoPrecos.CapacidadeHistorico / 2 + 4; v++)
            _book.Atualizar(Lote(1.85m + v / 1000m, 4.50m, versao: v), Agora); // 2 eventos por lote

        using var a = barramento.Assinar(antigo);

        Ler(a).Select(e => e.Tipo).Should().Equal("recarregar");
    }

    [Fact]
    public void Assinante_lento_e_desligado_com_motivo_e_os_outros_seguem()
    {
        var (barramento, _) = Barramento();
        var lento = barramento.Assinar();
        for (var v = 2; v < BarramentoPrecos.CapacidadeAssinante / 2 + 4; v++)
            _book.Atualizar(Lote(1.85m + v / 1000m, 4.50m, versao: v), Agora);

        lento.Estourou.Should().NotBeNull();
        barramento.Assinantes.Should().Be(0);
        using var novo = barramento.Assinar();
        _book.Atualizar(Lote(3m, 4.50m, versao: 99999), Agora);
        Ler(novo).Should().HaveCount(2);
    }
}
