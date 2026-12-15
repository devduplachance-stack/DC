using DuplaChance.Orquestrador;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// Avaliador de mercado e calculo do retorno: a logica do dinheiro. Tabelas de cenario por mercado.
// G = Ganha, P = Perdida, D = Devolvida.
public sealed class AvaliadorMercadoTests
{
    private static SettlementResult R(char c) => c switch
    {
        'G' => SettlementResult.Won,
        'P' => SettlementResult.Lost,
        'D' => SettlementResult.Void,
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    private static ResultadoSelecao Avaliar(string tipo, string opcao, int casa, int fora)
    {
        var (r, foraDeEscopo) = AvaliadorMercado.Padrao.Avaliar(tipo, opcao, new PlacarFinal(casa, fora));
        foraDeEscopo.Should().BeFalse($"{tipo}:{opcao} deveria ser conhecido");
        return r;
    }

    private static void Esperar(string tipo, string opcao, int casa, int fora, char esperado)
    {
        var r = Avaliar(tipo, opcao, casa, fora);
        r.Resultado.Should().Be(R(esperado), $"{tipo}:{opcao} com {casa}-{fora}");
        r.FatorDevolucao.Should().Be(esperado == 'D' ? 1m : 0m);
    }

    // ---------- futebol ----------

    [Theory]
    [InlineData(2, 1, 'G', 'P', 'P')] // vitoria casa
    [InlineData(1, 1, 'P', 'G', 'P')] // empate com gols
    [InlineData(0, 0, 'P', 'G', 'P')] // 0-0
    [InlineData(0, 3, 'P', 'P', 'G')] // vitoria fora
    [InlineData(4, 3, 'G', 'P', 'P')]
    public void Resultado_final_1x2(int c, int f, char casa, char empate, char fora)
    {
        Esperar("1x2", "casa", c, f, casa);
        Esperar("1x2", "empate", c, f, empate);
        Esperar("1x2", "fora", c, f, fora);
    }

    [Theory]
    [InlineData(2, 1, 'G', 'G', 'P')]
    [InlineData(1, 1, 'G', 'P', 'G')]
    [InlineData(0, 0, 'G', 'P', 'G')]
    [InlineData(0, 2, 'P', 'G', 'G')]
    public void Dupla_chance(int c, int f, char umX, char umDois, char xDois)
    {
        Esperar("dupla_chance", "1x", c, f, umX);
        Esperar("dupla_chance", "12", c, f, umDois);
        Esperar("dupla_chance", "x2", c, f, xDois);
    }

    [Theory]
    [InlineData(1, 1, 'G', 'P')]
    [InlineData(3, 2, 'G', 'P')]
    [InlineData(2, 0, 'P', 'G')]
    [InlineData(0, 1, 'P', 'G')]
    [InlineData(0, 0, 'P', 'G')]
    public void Ambas_marcam(int c, int f, char sim, char nao)
    {
        Esperar("ambas_marcam", "sim", c, f, sim);
        Esperar("ambas_marcam", "nao", c, f, nao);
    }

    [Theory]
    [InlineData("2.5", 2, 1, 'G', 'P')] // 3 gols, acima
    [InlineData("2.5", 1, 1, 'P', 'G')] // 2 gols, abaixo
    [InlineData("2.5", 0, 0, 'P', 'G')]
    [InlineData("1.5", 1, 1, 'G', 'P')]
    [InlineData("3.5", 2, 2, 'G', 'P')]
    [InlineData("3.5", 3, 0, 'P', 'G')]
    [InlineData("2.0", 1, 1, 'D', 'D')] // linha inteira igual ao total: push
    [InlineData("2.0", 2, 1, 'G', 'P')]
    [InlineData("2.0", 1, 0, 'P', 'G')]
    [InlineData("3.0", 2, 1, 'D', 'D')]
    public void Total_de_gols_over_under(string linha, int c, int f, char mais, char menos)
    {
        Esperar($"total_gols_{linha}", "mais", c, f, mais);
        Esperar($"total_gols_{linha}", "menos", c, f, menos);
    }

    [Fact]
    public void Linha_meia_nunca_da_push()
    {
        for (var total = 0; total <= 8; total++)
        {
            Avaliar("total_gols_2.5", "mais", total, 0).Resultado.Should().NotBe(SettlementResult.Void);
            Avaliar("total_gols_2.5", "menos", 0, total).Resultado.Should().NotBe(SettlementResult.Void);
            Avaliar("handicap_-1.5", "casa", total, 0).Resultado.Should().NotBe(SettlementResult.Void);
        }
    }

    [Theory]
    // linha do mandante; o visitante tem a oposta
    [InlineData("-1.5", 2, 0, 'G', 'P')] // casa vence por 2: cobre -1.5
    [InlineData("-1.5", 1, 0, 'P', 'G')] // vence por 1: nao cobre
    [InlineData("-1.5", 1, 1, 'P', 'G')]
    [InlineData("+1.5", 0, 1, 'G', 'P')] // casa perde por 1 com +1.5: ganha
    [InlineData("+1.5", 0, 2, 'P', 'G')]
    [InlineData("-1.0", 2, 1, 'D', 'D')] // vence por 1 com -1: push
    [InlineData("-1.0", 3, 1, 'G', 'P')]
    [InlineData("-1.0", 1, 1, 'P', 'G')]
    [InlineData("0.0", 1, 1, 'D', 'D')]  // handicap 0 com empate: push (draw no bet)
    [InlineData("0.0", 2, 1, 'G', 'P')]
    [InlineData("+2.0", 0, 2, 'D', 'D')]
    [InlineData("+2.0", 1, 2, 'G', 'P')]
    public void Handicap_de_gols(string linha, int c, int f, char casa, char fora)
    {
        Esperar($"handicap_{linha}", "casa", c, f, casa);
        Esperar($"handicap_{linha}", "fora", c, f, fora);
    }

    [Theory]
    [InlineData("2-1", 2, 1, 'G')]
    [InlineData("2-1", 1, 2, 'P')]
    [InlineData("2-1", 2, 2, 'P')]
    [InlineData("0-0", 0, 0, 'G')]
    [InlineData("0-0", 1, 0, 'P')]
    [InlineData("3-3", 3, 3, 'G')]
    public void Placar_exato(string opcao, int c, int f, char esperado)
        => Esperar("placar_exato", opcao, c, f, esperado);

    [Theory]
    [InlineData(0, 1, 'G', 'P', 'P')]
    [InlineData(1, 0, 'G', 'P', 'P')]
    [InlineData(1, 1, 'P', 'G', 'P')]
    [InlineData(2, 1, 'P', 'G', 'P')]
    [InlineData(3, 1, 'P', 'P', 'G')]
    [InlineData(2, 2, 'P', 'P', 'G')]
    public void Faixa_de_gols(int c, int f, char zeroUm, char doisTres, char quatroMais)
    {
        Esperar("faixa_gols", "0-1", c, f, zeroUm);
        Esperar("faixa_gols", "2-3", c, f, doisTres);
        Esperar("faixa_gols", "4+", c, f, quatroMais);
    }

    // ---------- sem empate (NBA/NFL), em pontos ----------

    [Theory]
    [InlineData(112, 104, 'G', 'P')] // NBA casa
    [InlineData(98, 101, 'P', 'G')]  // NBA fora
    [InlineData(27, 24, 'G', 'P')]   // NFL casa
    [InlineData(17, 31, 'P', 'G')]   // NFL fora
    [InlineData(20, 20, 'D', 'D')]   // NFL empate depois da prorrogacao: devolvida
    public void Vencedor_duas_vias(int c, int f, char casa, char fora)
    {
        Esperar("vencedor", "casa", c, f, casa);
        Esperar("vencedor", "fora", c, f, fora);
    }

    [Theory]
    [InlineData("220.5", 112, 110, 'G', 'P')] // 222
    [InlineData("220.5", 110, 109, 'P', 'G')] // 219
    [InlineData("221.0", 111, 110, 'D', 'D')] // 221: push
    [InlineData("44.5", 24, 21, 'G', 'P')]    // NFL 45
    [InlineData("44.5", 20, 17, 'P', 'G')]
    public void Total_de_pontos(string linha, int c, int f, char mais, char menos)
    {
        Esperar($"total_pontos_{linha}", "mais", c, f, mais);
        Esperar($"total_pontos_{linha}", "menos", c, f, menos);
    }

    [Theory]
    [InlineData("-5.5", 110, 100, 'G', 'P')]
    [InlineData("-5.5", 105, 100, 'P', 'G')]
    [InlineData("-3.0", 24, 21, 'D', 'D')] // NFL: vence por 3 com -3, push
    [InlineData("+3.5", 21, 24, 'G', 'P')]
    [InlineData("+7.0", 17, 24, 'D', 'D')]
    public void Handicap_de_pontos(string linha, int c, int f, char casa, char fora)
    {
        Esperar($"handicap_{linha}", "casa", c, f, casa);
        Esperar($"handicap_{linha}", "fora", c, f, fora);
    }

    // ---------- linhas de quarto: duas metades ----------
    // GG = ganha+ganha, GD = ganha+devolve (meia-ganha), DP = devolve+perde (meia-perdida), PP = perde+perde.

    private static ResultadoSelecao Quarto(string metades) => metades switch
    {
        "GG" => ResultadoSelecao.Ganha,
        "GD" => ResultadoSelecao.MeioGanha,
        "DP" => ResultadoSelecao.MeioPerdida,
        "PP" => ResultadoSelecao.Perdida,
        _ => throw new ArgumentOutOfRangeException(nameof(metades)),
    };

    [Theory]
    // total 2.25 = 2.0 + 2.5
    [InlineData("total_gols_2.25", "mais", 3, 0, "GG")]
    [InlineData("total_gols_2.25", "mais", 1, 1, "DP")]
    [InlineData("total_gols_2.25", "mais", 1, 0, "PP")]
    [InlineData("total_gols_2.25", "menos", 1, 0, "GG")]
    [InlineData("total_gols_2.25", "menos", 2, 0, "GD")]
    [InlineData("total_gols_2.25", "menos", 2, 1, "PP")]
    // total 2.75 = 2.5 + 3.0
    [InlineData("total_gols_2.75", "mais", 2, 1, "GD")]
    [InlineData("total_gols_2.75", "mais", 4, 0, "GG")]
    [InlineData("total_gols_2.75", "menos", 2, 1, "DP")]
    [InlineData("total_gols_2.75", "menos", 2, 0, "GG")]
    // handicap -0.75 = -0.5 + -1.0 (linha do mandante; "fora" recebe +0.75)
    [InlineData("handicap_-0.75", "casa", 2, 0, "GG")]
    [InlineData("handicap_-0.75", "casa", 1, 0, "GD")]
    [InlineData("handicap_-0.75", "casa", 0, 0, "PP")]
    [InlineData("handicap_-0.75", "fora", 1, 0, "DP")]
    [InlineData("handicap_-0.75", "fora", 0, 0, "GG")]
    [InlineData("handicap_-0.75", "fora", 2, 0, "PP")]
    // handicap +0.25 = 0.0 + +0.5
    [InlineData("handicap_+0.25", "casa", 1, 1, "GD")]
    [InlineData("handicap_+0.25", "casa", 2, 1, "GG")]
    [InlineData("handicap_+0.25", "casa", 0, 1, "PP")]
    [InlineData("handicap_+0.25", "fora", 1, 1, "DP")]
    [InlineData("handicap_+0.25", "fora", 0, 1, "GG")]
    // handicap -0.25 = 0.0 + -0.5
    [InlineData("handicap_-0.25", "casa", 1, 1, "DP")]
    [InlineData("handicap_-0.25", "fora", 1, 1, "GD")]
    // pontos (basquete): 160.25 = 160.0 + 160.5; handicap -5.75 = -5.5 + -6.0
    [InlineData("total_pontos_160.25", "mais", 80, 80, "DP")]
    [InlineData("total_pontos_160.25", "menos", 80, 80, "GD")]
    [InlineData("total_pontos_160.25", "mais", 81, 80, "GG")]
    [InlineData("total_pontos_160.25", "mais", 79, 80, "PP")]
    [InlineData("handicap_-5.75", "casa", 86, 80, "GD")]
    [InlineData("handicap_-5.75", "casa", 87, 80, "GG")]
    [InlineData("handicap_-5.75", "fora", 86, 80, "DP")]
    [InlineData("handicap_-5.75", "casa", 85, 80, "PP")]
    public void Linha_de_quarto_liquida_em_duas_metades(string tipo, string opcao, int casa, int fora, string metades)
        => Avaliar(tipo, opcao, casa, fora).Should().Be(Quarto(metades), $"{tipo}:{opcao} com {casa}-{fora}");

    [Theory]
    [InlineData("GG", 1.90, 1.90)]
    [InlineData("GD", 1.90, 1.45)] // (odd + 1) / 2
    [InlineData("DP", 1.90, 0.50)]
    [InlineData("PP", 1.90, 0.00)]
    public void Multiplicador_da_linha_de_quarto(string metades, double odd, double esperado)
        => Quarto(metades).Multiplicador((decimal)odd).Should().Be((decimal)esperado);

    [Fact]
    public void Metades_combinam_os_dois_resultados()
    {
        ResultadoSelecao.Metades(ResultadoSelecao.Ganha, ResultadoSelecao.Ganha).Should().Be(ResultadoSelecao.Ganha);
        ResultadoSelecao.Metades(ResultadoSelecao.Ganha, ResultadoSelecao.Devolvida).Should().Be(ResultadoSelecao.MeioGanha);
        ResultadoSelecao.Metades(ResultadoSelecao.Devolvida, ResultadoSelecao.Ganha).Should().Be(ResultadoSelecao.MeioGanha);
        ResultadoSelecao.Metades(ResultadoSelecao.Devolvida, ResultadoSelecao.Perdida).Should().Be(ResultadoSelecao.MeioPerdida);
        ResultadoSelecao.Metades(ResultadoSelecao.Perdida, ResultadoSelecao.Perdida).Should().Be(ResultadoSelecao.Perdida);
        ResultadoSelecao.Metades(ResultadoSelecao.Devolvida, ResultadoSelecao.Devolvida).Should().Be(ResultadoSelecao.Devolvida);
    }

    [Theory]
    [InlineData(100, 1.90, "GD", StatusBilhete.Ganho, 145.00)]
    [InlineData(100, 1.90, "DP", StatusBilhete.Perdido, 50.00)]
    [InlineData(100, 1.90, "PP", StatusBilhete.Perdido, 0.00)]
    [InlineData(10, 2.00, "GD", StatusBilhete.Ganho, 15.00)]
    public void Retorno_da_simples_de_quarto_e_status_pelo_valor_pago(
        double stake, double odd, string metades, StatusBilhete status, double pago)
        => CalculoRetorno.Calcular((decimal)stake, [((decimal)odd, Quarto(metades))])
            .Should().Be((status, (decimal)pago));

    [Fact]
    public void Devolvido_so_no_void_puro_e_o_empate_apurado_e_ganho()
    {
        // void puro: todas anuladas
        CalculoRetorno.Calcular(10m, [(1.85m, ResultadoSelecao.Devolvida), (2.10m, ResultadoSelecao.Devolvida)])
            .Should().Be((StatusBilhete.Devolvido, 10m));
        // empate apurado: ganha a 2.00 (x2) x meia-derrota (x0.5) = stake, sem nenhuma perna anulada
        CalculoRetorno.Calcular(10m, [(2.00m, ResultadoSelecao.Ganha), (1.90m, ResultadoSelecao.MeioPerdida)])
            .Should().Be((StatusBilhete.Ganho, 10m));
        // meio ganho a 3.00 (x2) x meio perdido (x0.5) = stake
        CalculoRetorno.Calcular(10m, [(3.00m, ResultadoSelecao.MeioGanha), (1.90m, ResultadoSelecao.MeioPerdida)])
            .Should().Be((StatusBilhete.Ganho, 10m));
        // perna anulada + meia-derrota: 10 x 1 x 0.5 = 5 (nao e void puro, retorno abaixo): Perdido
        CalculoRetorno.Calcular(10m, [(2.00m, ResultadoSelecao.Devolvida), (1.90m, ResultadoSelecao.MeioPerdida)])
            .Should().Be((StatusBilhete.Perdido, 5m));
    }

    [Fact]
    public void Multipla_com_perna_meia_ganha_multiplica_o_fator_fracionado()
    {
        // 10 x 1.85 x ((2.00 + 1) / 2) = 27.75
        CalculoRetorno.Calcular(10m, [(1.85m, ResultadoSelecao.Ganha), (2.00m, ResultadoSelecao.MeioGanha)])
            .Should().Be((StatusBilhete.Ganho, 27.75m));
        // meia-perdida numa multipla: 10 x 1.85 x 0.5 = 9.25 (< stake: Perdido, mas devolve 9.25)
        CalculoRetorno.Calcular(10m, [(1.85m, ResultadoSelecao.Ganha), (2.00m, ResultadoSelecao.MeioPerdida)])
            .Should().Be((StatusBilhete.Perdido, 9.25m));
        CalculoRetorno.Calcular(10m, [(1.85m, ResultadoSelecao.Devolvida), (2.00m, ResultadoSelecao.Devolvida)])
            .Should().Be((StatusBilhete.Devolvido, 10m));
    }

    // ---------- fora de escopo e extensao ----------

    [Theory]
    [InlineData("handicap_-0.6", "casa")]  // linha que nao e multipla de 0.25
    [InlineData("escanteios_9.5", "mais")]  // mercado desconhecido
    [InlineData("1x2", "talvez")]          // opcao desconhecida
    [InlineData("total_gols_x", "mais")]   // linha invalida
    [InlineData("placar_exato", "outro")]
    public void Fora_de_escopo_e_devolvida_e_sinalizada(string tipo, string opcao)
    {
        var (r, foraDeEscopo) = AvaliadorMercado.Padrao.Avaliar(tipo, opcao, new PlacarFinal(2, 1));
        foraDeEscopo.Should().BeTrue();
        r.Should().Be(ResultadoSelecao.Devolvida);
    }

    private sealed class AvaliadorTenis : IAvaliadorMercado
    {
        // Placar em sets: vencedor do jogo.
        public ResultadoSelecao? Avaliar(string tipo, string opcao, PlacarFinal p)
            => tipo == "vencedor_sets" ? ResultadoSelecao.De(opcao == "casa" ? p.Casa > p.Fora : p.Fora > p.Casa) : null;
    }

    [Fact]
    public void Avaliador_extra_pluga_sem_mudar_os_existentes()
    {
        var avaliador = new AvaliadorMercado([new AvaliadorTenis()]);

        avaliador.Avaliar("vencedor_sets", "fora", new PlacarFinal(1, 2)).Resultado.Should().Be(ResultadoSelecao.Ganha);
        avaliador.Avaliar("1x2", "casa", new PlacarFinal(1, 2)).Resultado.Should().Be(ResultadoSelecao.Perdida);
    }

    [Theory]
    [InlineData("fla-cor", "fla-cor:1x2", "fla-cor:1x2:casa", "1x2", "casa")]
    [InlineData("pal-sao", "pal-sao:total_gols_2.5", "pal-sao:total_gols_2.5:mais", "total_gols_2.5", "mais")]
    [InlineData("abc123", "abc123:handicap_-1.5", "abc123:handicap_-1.5:fora", "handicap_-1.5", "fora")]
    [InlineData("1035:x", "1035:x:faixa_gols", "1035:x:faixa_gols:4+", "faixa_gols", "4+")] // id de jogo com ":"
    public void Tipo_e_opcao_saem_dos_ids_pelo_prefixo(string jogo, string mercado, string selecao, string tipo, string opcao)
        => AvaliadorMercado.TipoEOpcao(jogo, mercado, selecao).Should().Be((tipo, opcao));

    // ---------- retorno do bilhete ----------

    private static (StatusBilhete, decimal) Retorno(decimal stake, params (decimal Odd, char? R)[] pernas)
        => CalculoRetorno.Calcular(stake, pernas.Select(p => (p.Odd, p.R is { } c
            ? (ResultadoSelecao?)(c == 'G' ? ResultadoSelecao.Ganha : c == 'P' ? ResultadoSelecao.Perdida : ResultadoSelecao.Devolvida)
            : null)).ToList());

    [Fact]
    public void Simples_ganha_paga_stake_vezes_odd_travada()
        => Retorno(100m, (1.85m, 'G')).Should().Be((StatusBilhete.Ganho, 185m));

    [Fact]
    public void Simples_perdida_paga_zero()
        => Retorno(100m, (1.85m, 'P')).Should().Be((StatusBilhete.Perdido, 0m));

    [Fact]
    public void Simples_devolvida_devolve_o_stake()
        => Retorno(37.5m, (1.85m, 'D')).Should().Be((StatusBilhete.Devolvido, 37.5m));

    [Fact]
    public void Multipla_ganha_paga_o_produto_das_odds()
        => Retorno(10m, (1.85m, 'G'), (2.10m, 'G'), (1.50m, 'G')).Should().Be((StatusBilhete.Ganho, 58.28m)); // 10 x 5.8275

    [Fact]
    public void Multipla_com_uma_perna_perdida_zera_mesmo_com_perna_pendente()
        => Retorno(10m, (1.85m, 'G'), (2.10m, 'P'), (1.50m, null)).Should().Be((StatusBilhete.Perdido, 0m));

    [Fact]
    public void Multipla_com_perna_devolvida_vale_fator_1()
        => Retorno(10m, (1.85m, 'G'), (2.10m, 'D')).Should().Be((StatusBilhete.Ganho, 18.50m));

    [Fact]
    public void Multipla_com_todas_devolvidas_devolve_o_stake()
        => Retorno(10m, (1.85m, 'D'), (2.10m, 'D')).Should().Be((StatusBilhete.Devolvido, 10m));

    [Fact]
    public void Multipla_com_perna_pendente_e_sem_perdida_segue_aberta()
        => Retorno(10m, (1.85m, 'G'), (2.10m, null)).Item1.Should().Be(StatusBilhete.Aberto);

    [Fact]
    public void Retorno_arredonda_em_centavos_como_o_premio_do_aceite()
        => Retorno(3.33m, (1.85m, 'G')).Should().Be((StatusBilhete.Ganho, 6.16m)); // 6.1605
}
