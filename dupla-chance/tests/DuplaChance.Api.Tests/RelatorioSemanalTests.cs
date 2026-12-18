using DuplaChance.Api;
using DuplaChance.Auditoria;
using DuplaChance.Carteira;
using DuplaChance.Identidade;
using DuplaChance.Orquestrador;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Api.Tests;

// Relatorio semanal: numeros agregados certos, um envio por semana (mesmo apos reiniciar), flag respeitada e
// falha do Brevo so loga (com teto de tentativas).
public sealed class RelatorioSemanalTests
{
    private static readonly TimeSpan Br = TimeSpan.FromHours(-3);
    private static DateTimeOffset Em(int dia, int hora = 12) => new(2026, 12, dia, hora, 0, 0, Br);

    // Terca 15/12 10h: o ultimo envio foi segunda 14/12 8h, semana [07/12 8h, 14/12 8h).
    private static readonly DateTimeOffset Agora = Em(15, 10);

    private static readonly Guid Cliente1 = Guid.NewGuid(), Cliente2 = Guid.NewGuid(), Cliente3 = Guid.NewGuid();

    private sealed class EnvioFalso : IEnvioEmail
    {
        public bool Aceita { get; set; } = true;
        public List<MensagemEmail> Enviados { get; } = new();
        public int Chamadas { get; private set; }

        public Task<bool> EnviarAsync(MensagemEmail mensagem, CancellationToken ct)
        {
            Chamadas++;
            if (Aceita) Enviados.Add(mensagem);
            return Task.FromResult(Aceita);
        }
    }

    private static ServiceProvider Servicos(Action<OpcoesRelatorioSemanal> opcoes, EnvioFalso envio)
    {
        var nome = Guid.NewGuid().ToString("N");
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddDbContext<OrquestradorDbContext>(o => o.UseInMemoryDatabase("orq-" + nome));
        s.AddDbContext<CarteiraDbContext>(o => o.UseInMemoryDatabase("cart-" + nome));
        s.AddDbContext<IdentidadeDbContext>(o => o.UseInMemoryDatabase("id-" + nome));
        s.AddDbContext<AuditoriaDbContext>(o => o.UseInMemoryDatabase("aud-" + nome));
        s.AddScoped<AuditoriaService>();
        s.AddScoped<IRegistroAuditoria>(sp => sp.GetRequiredService<AuditoriaService>());
        s.AddScoped<MontadorRelatorioSemanal>();
        s.Configure(opcoes);
        s.AddSingleton<IEnvioEmail>(envio);
        s.AddSingleton<ServicoRelatorioSemanal>();
        var sp = s.BuildServiceProvider();
        Semear(sp);
        return sp;
    }

    private static Bilhete Bilhete(Guid cliente, decimal valor, decimal odd, DateTimeOffset criado,
        params (string Jogo, string Liga, string Casa, string Fora)[] pernas)
    {
        var selecoes = pernas.Select(p =>
        {
            var s = new BilheteSelecao(p.Jogo, p.Jogo + ":1x2", p.Jogo + ":1x2:casa", odd, 1);
            s.Descrever(p.Casa, p.Fora, p.Liga, "Resultado final", p.Casa, null);
            return s;
        });
        return new Bilhete(Guid.NewGuid(), cliente, Guid.NewGuid().ToString(), pernas.Length > 1 ? BetType.Multipla : BetType.Simples,
            valor, odd, valor * odd, false, null, criado, selecoes);
    }

    private static void Semear(IServiceProvider sp)
    {
        using var escopo = sp.CreateScope();
        var orq = escopo.ServiceProvider.GetRequiredService<OrquestradorDbContext>();
        var premier = ("f1", "Premier League", "Arsenal", "Chelsea");
        var laLiga = ("f2", "La Liga", "Real Madrid", "Barcelona");
        var serieA = ("f3", "Serie A", "Milan", "Inter");

        var ganho = Bilhete(Cliente1, 100m, 2m, Em(8), premier);
        ganho.MarcarGanho(Em(9));                                     // retorno 200
        var perdido = Bilhete(Cliente2, 50m, 3m, Em(10), premier, laLiga);
        perdido.MarcarPerdido(Em(11));                                // retorno 0
        var cashout = Bilhete(Cliente1, 30m, 2m, Em(12), serieA);
        cashout.EncerrarPorCashout(20m, Em(13));                      // retorno 20
        var aberto = Bilhete(Cliente3, 40m, 3m, Em(13), laLiga);      // aberto, na semana
        var antigo = Bilhete(Cliente3, 999m, 2m, Em(1), serieA);      // aberto, fora da semana
        orq.Bilhetes.AddRange(ganho, perdido, cashout, aberto, antigo);
        orq.SaveChanges();

        var id = escopo.ServiceProvider.GetRequiredService<IdentidadeDbContext>();
        id.Usuarios.AddRange(
            new Usuario("novo@teste.dev", "x", Perfil.Cliente, Em(9)),
            new Usuario("velho@teste.dev", "x", Perfil.Cliente, Em(1)),
            new Usuario("gerente@teste.dev", "x", Perfil.Gerente, Em(9)));
        id.SaveChanges();

        var cart = escopo.ServiceProvider.GetRequiredService<CarteiraDbContext>();
        cart.Fechamentos.AddRange(
            new FechamentoSemana(Cliente1, new DateTimeOffset(2026, 12, 13, 23, 59, 0, Br), 80m, 80m, 0m),
            new FechamentoSemana(Cliente2, new DateTimeOffset(2026, 12, 13, 23, 59, 0, Br), -50m, 0m, 0m),
            new FechamentoSemana(Cliente1, new DateTimeOffset(2026, 12, 6, 23, 59, 0, Br), 10m, 10m, 0m));
        cart.SaveChanges();
    }

    private static void Ligado(OpcoesRelatorioSemanal o)
    {
        o.Habilitado = true;
        o.Destinatarios = "dono@teste.dev; socio@teste.dev";
    }

    [Fact]
    public void Periodo_e_a_semana_antes_do_ultimo_envio_de_segunda_8h()
    {
        var o = new OpcoesRelatorioSemanal();
        AgendaRelatorioSemanal.Periodo(Agora, o).Should().Be((Em(7, 8), Em(14, 8)));
        AgendaRelatorioSemanal.Periodo(Em(14, 8), o).Should().Be((Em(7, 8), Em(14, 8)), "no horario exato ja vale");
        AgendaRelatorioSemanal.Periodo(Em(14, 7), o).Should().Be((new DateTimeOffset(2026, 11, 30, 8, 0, 0, Br), Em(7, 8)), "antes das 8h vale a semana anterior");
        AgendaRelatorioSemanal.Periodo(Em(17, 10), new OpcoesRelatorioSemanal { DiaSemana = DayOfWeek.Wednesday, Hora = 9 })
            .Should().Be((Em(9, 9), Em(16, 9)));
    }

    [Fact]
    public void Numeros_da_semana_batem_com_os_bilhetes_cadastros_e_fechamentos()
    {
        using var sp = Servicos(Ligado, new EnvioFalso());
        using var escopo = sp.CreateScope();

        var r = escopo.ServiceProvider.GetRequiredService<MontadorRelatorioSemanal>().Montar(Em(7, 8), Em(14, 8));

        r.Apostas.Should().Be(4);
        r.Volume.Should().Be(220m);
        r.BilhetesLiquidados.Should().Be(3);
        r.StakeLiquidado.Should().Be(180m);
        r.RetornoPago.Should().Be(220m);
        r.ResultadoCasa.Should().Be(-40m);
        r.MargemRealizada.Should().Be(-0.2222m);
        r.ClientesAtivos.Should().Be(3);
        r.NovosCadastros.Should().Be(1, "so clientes cadastrados na semana; gerente nao conta");
        r.Cashouts.Should().Be(1);
        r.ValorCashouts.Should().Be(20m);
        r.Pagamentos.Should().Be(1);
        r.ValorPagamentos.Should().Be(80m);
        r.TopLigas.Should().Equal(
            new ItemVolume("Premier League", 2, 125m),
            new ItemVolume("La Liga", 2, 65m),
            new ItemVolume("Serie A", 1, 30m));
        r.TopJogos[0].Should().Be(new ItemVolume("Arsenal x Chelsea", 2, 125m));
        r.BilhetesAbertos.Should().Be(2);
        r.StakeAberto.Should().Be(1039m);
        r.PremioPotencialAberto.Should().Be(120m + 1998m);
    }

    [Fact]
    public async Task Envia_uma_vez_por_semana_mesmo_reiniciando_e_sem_dados_de_cliente()
    {
        var envio = new EnvioFalso();
        using var sp = Servicos(Ligado, envio);

        (await sp.GetRequiredService<ServicoRelatorioSemanal>().EnviarSeDevidoAsync(Agora, default))
            .Should().Be(ServicoRelatorioSemanal.Desfecho.Enviado);
        envio.Enviados.Select(m => m.Para).Should().Equal("dono@teste.dev", "socio@teste.dev");
        var email = envio.Enviados[0];
        email.Texto.Should().Contain("Volume apostado: R$ 220,00").And.Contain("Margem realizada: -22,2%")
            .And.Contain("Premier League");
        foreach (var segredo in new[] { Cliente1.ToString(), "novo@teste.dev", "velho@teste.dev" })
        {
            email.Texto.Should().NotContain(segredo);
            email.Html.Should().NotContain(segredo);
        }

        (await sp.GetRequiredService<ServicoRelatorioSemanal>().EnviarSeDevidoAsync(Agora.AddHours(1), default))
            .Should().Be(ServicoRelatorioSemanal.Desfecho.JaEnviado);
        // Reinicio: servico novo, mesma auditoria no banco.
        var reiniciado = new ServicoRelatorioSemanal(sp.GetRequiredService<IServiceScopeFactory>(), envio,
            sp.GetRequiredService<IOptionsMonitor<OpcoesRelatorioSemanal>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ServicoRelatorioSemanal>>());
        (await reiniciado.EnviarSeDevidoAsync(Agora.AddDays(2), default)).Should().Be(ServicoRelatorioSemanal.Desfecho.JaEnviado);
        envio.Chamadas.Should().Be(2);

        using var escopo = sp.CreateScope();
        var registro = escopo.ServiceProvider.GetRequiredService<AuditoriaDbContext>().Registros
            .Single(r => r.Acao == AcaoAuditoria.RelatorioSemanalEnviado);
        registro.AtorPerfil.Should().Be(Perfis.Sistema);
        registro.LerDetalhes()["destinatarios"].Should().Be("2");

        // Semana seguinte: envia de novo.
        (await sp.GetRequiredService<ServicoRelatorioSemanal>().EnviarSeDevidoAsync(Em(21, 9), default))
            .Should().Be(ServicoRelatorioSemanal.Desfecho.Enviado);
        envio.Chamadas.Should().Be(4);
    }

    [Fact]
    public async Task Respeita_a_flag_e_exige_destinatario()
    {
        var envio = new EnvioFalso();
        using (var sp = Servicos(o => o.Destinatarios = "dono@teste.dev", envio))
            (await sp.GetRequiredService<ServicoRelatorioSemanal>().EnviarSeDevidoAsync(Agora, default))
                .Should().Be(ServicoRelatorioSemanal.Desfecho.Desligado);
        using (var sp = Servicos(o => { o.Habilitado = true; o.Destinatarios = " , sem-arroba "; }, envio))
            (await sp.GetRequiredService<ServicoRelatorioSemanal>().EnviarSeDevidoAsync(Agora, default))
                .Should().Be(ServicoRelatorioSemanal.Desfecho.SemDestinatario);
        envio.Chamadas.Should().Be(0);
    }

    [Fact]
    public async Task Falha_do_Brevo_nao_marca_como_enviado_e_para_apos_o_teto_de_tentativas()
    {
        var envio = new EnvioFalso { Aceita = false };
        using var sp = Servicos(o => { o.Habilitado = true; o.Destinatarios = "dono@teste.dev"; }, envio);
        var servico = sp.GetRequiredService<ServicoRelatorioSemanal>();

        for (var i = 0; i < ServicoRelatorioSemanal.MaxTentativas; i++)
            (await servico.EnviarSeDevidoAsync(Agora.AddHours(i), default)).Should().Be(ServicoRelatorioSemanal.Desfecho.Falhou);
        (await servico.EnviarSeDevidoAsync(Agora.AddHours(5), default)).Should().Be(ServicoRelatorioSemanal.Desfecho.Desistiu);
        envio.Chamadas.Should().Be(ServicoRelatorioSemanal.MaxTentativas);

        using var escopo = sp.CreateScope();
        escopo.ServiceProvider.GetRequiredService<AuditoriaDbContext>().Registros.Should().BeEmpty();
    }

    [Fact]
    public async Task No_maximo_um_envio_por_semana_com_ciclos_horarios_e_reinicios()
    {
        var envio = new EnvioFalso();
        using var sp = Servicos(o => { o.Habilitado = true; o.Destinatarios = "dono@teste.dev"; }, envio);
        ServicoRelatorioSemanal NovoProcesso() => new(sp.GetRequiredService<IServiceScopeFactory>(), envio,
            sp.GetRequiredService<IOptionsMonitor<OpcoesRelatorioSemanal>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ServicoRelatorioSemanal>>());

        // Todos os ciclos horarios de segunda 14/12 8h ate segunda 21/12 7h, "reiniciando a API" a cada 6 ciclos.
        var servico = NovoProcesso();
        var enviados = 0;
        for (var h = 0; h < 7 * 24; h++)
        {
            if (h % 6 == 0) servico = NovoProcesso();
            if (await servico.EnviarSeDevidoAsync(Em(14, 8).AddHours(h), default) == ServicoRelatorioSemanal.Desfecho.Enviado)
                enviados++;
        }

        enviados.Should().Be(1);
        envio.Chamadas.Should().Be(1, "um destinatario, um envio na semana inteira");
        using (var escopo = sp.CreateScope())
            escopo.ServiceProvider.GetRequiredService<AuditoriaDbContext>().Registros
                .Count(r => r.Acao == AcaoAuditoria.RelatorioSemanalEnviado).Should().Be(1);

        // Virou a semana (segunda 21/12 8h): processo novo envia a semana seguinte, uma vez.
        (await NovoProcesso().EnviarSeDevidoAsync(Em(21, 8), default)).Should().Be(ServicoRelatorioSemanal.Desfecho.Enviado);
        (await NovoProcesso().EnviarSeDevidoAsync(Em(21, 9), default)).Should().Be(ServicoRelatorioSemanal.Desfecho.JaEnviado);
        envio.Chamadas.Should().Be(2);
    }

    [Theory]
    [InlineData(1234.56, "R$ 1.234,56")]
    [InlineData(1234567.89, "R$ 1.234.567,89")]
    [InlineData(0.5, "R$ 0,50")]
    [InlineData(0, "R$ 0,00")]
    [InlineData(-1234.56, "-R$ 1.234,56")]
    public void Reais_no_padrao_brasileiro_mesmo_em_cultura_invariante(double valor, string esperado)
        => EmailRelatorioSemanal.Reais((decimal)valor).Should().Be(esperado);

    [Fact]
    public void Percentual_e_inteiros_no_padrao_brasileiro()
    {
        EmailRelatorioSemanal.Pct(0.123m).Should().Be("12,3%");
        EmailRelatorioSemanal.Pct(-0.2222m).Should().Be("-22,2%");
        EmailRelatorioSemanal.Pct(1.5m).Should().Be("150,0%");
        EmailRelatorioSemanal.Pct(null).Should().Be("–");
        EmailRelatorioSemanal.Inteiro(12345).Should().Be("12.345");
        System.Globalization.CultureInfo.CurrentCulture.Name.Should().BeEmpty("a suite roda como a API: InvariantGlobalization");
    }
}
