using DuplaChance.BackOffice;
using DuplaChance.Seguranca;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DuplaChance.Tests;

public sealed class FatorOddsRegraTests
{
    [Theory]
    [InlineData(1.85, 0, 1.85)]
    [InlineData(1.85, 10, 2.04)]   // 2.035 -> 2.04
    [InlineData(1.85, -10, 1.66)]  // 1.665 -> 1.66 (Math.Round padrao: para o par)
    [InlineData(2.00, -15, 1.70)]
    [InlineData(3.40, 15, 3.91)]
    [InlineData(4.50, 50, 6.75)]
    [InlineData(1.50, -50, 1.01)]  // 0.75 -> piso 1.01
    [InlineData(1.02, -5, 1.01)]   // 0.969 -> piso
    public void Aplica_odd_base_vezes_um_mais_fator_arredondada_com_piso(decimal baseOdd, decimal fator, decimal esperada)
        => FatorOdds.Aplicar(baseOdd, fator).Should().Be(esperada);

    [Theory]
    [InlineData(1.00)]
    [InlineData(0.50)]
    public void Odd_base_invalida_nao_e_consertada_pelo_piso(decimal baseOdd)
        => FatorOdds.Aplicar(baseOdd, 10m).Should().Be(baseOdd);

    [Theory]
    [InlineData(-50)]
    [InlineData(50)]
    [InlineData(0)]
    [InlineData(-7.5)]
    [InlineData(12.25)]
    public void Aceita_valores_na_faixa_com_ate_duas_casas(decimal fator)
        => FatorOdds.Validar(fator).Should().BeNull();

    [Theory]
    [InlineData(-50.01, "faixa")]
    [InlineData(50.01, "faixa")]
    [InlineData(100, "faixa")]
    [InlineData(1.234, "2 casas")]
    public void Recusa_fora_da_faixa_ou_com_mais_de_duas_casas(decimal fator, string trecho)
        => FatorOdds.Validar(fator).Should().Contain(trecho);
}

/// <summary>Servico + memoria vigente sobre SQLite: persiste, audita, vale na hora e sobrevive a restart.</summary>
public sealed class FatorOddsServiceTests : IDisposable
{
    private static readonly Ator Admin = new(Guid.NewGuid(), Perfis.Admin, "admin@x");

    private readonly SqliteConnection _conexao = new("DataSource=:memory:");
    private readonly AuditoriaFalsa _auditoria = new();
    private readonly RelogioFixo _relogio = new(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
    private ServiceProvider _sp;

    public FatorOddsServiceTests()
    {
        _conexao.Open();
        _sp = Montar();
        using var escopo = _sp.CreateScope();
        escopo.ServiceProvider.GetRequiredService<BackOfficeDbContext>().Database.EnsureCreated();
    }

    /// <summary>Um "processo" da API: provider novo (memoria vazia) sobre o mesmo banco.</summary>
    private ServiceProvider Montar()
    {
        var s = new ServiceCollection();
        s.AddDbContext<BackOfficeDbContext>(o => o
            .UseSqlite(_conexao)
            .ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>());
        s.AddSingleton<FatorOddsVigente>();
        s.AddSingleton<IRegistroAuditoria>(_auditoria);
        s.AddSingleton<TimeProvider>(_relogio);
        s.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        s.AddScoped<FatorOddsService>();
        return s.BuildServiceProvider();
    }

    private Task<AlteracaoFatorOdds> Alterar(decimal fator)
    {
        var escopo = _sp.CreateScope();
        return escopo.ServiceProvider.GetRequiredService<FatorOddsService>().AlterarAsync(fator, Admin);
    }

    private FatorOddsVigente Vigente => _sp.GetRequiredService<FatorOddsVigente>();

    public void Dispose()
    {
        _sp.Dispose();
        _conexao.Dispose();
    }

    [Fact]
    public void Sem_configuracao_o_fator_e_zero_e_a_odd_nao_muda()
    {
        Vigente.Fator.Should().Be(0m);
        Vigente.Ajustar(1.85m).Should().Be(1.85m);
    }

    [Fact]
    public async Task Alterar_grava_vale_na_hora_e_audita_anterior_e_novo()
    {
        Vigente.Ajustar(2.00m).Should().Be(2.00m); // memoria ja carregada com o padrao

        var r = await Alterar(-10m);

        r.Erro.Should().BeNull();
        r.Estado!.FatorPercentual.Should().Be(-10m);
        r.Estado.AtualizadoPor.Should().Be("admin@x");
        r.Estado.AtualizadoEm.Should().Be(_relogio.Agora);
        Vigente.Ajustar(2.00m).Should().Be(1.80m);

        var e = _auditoria.Eventos.Should().ContainSingle().Subject;
        e.Acao.Should().Be(AcaoAuditoria.FatorOddsAlterado);
        e.Ator.Should().Be(Admin);
        e.ClienteId.Should().BeNull();
        e.Detalhes["anterior"].Should().Be("0.00");
        e.Detalhes["novo"].Should().Be("-10.00");
    }

    [Fact]
    public async Task Zerar_volta_ao_padrao_e_audita()
    {
        await Alterar(15m);
        await Alterar(0m);

        Vigente.Fator.Should().Be(0m);
        _auditoria.Eventos.Select(e => (e.Detalhes["anterior"], e.Detalhes["novo"]))
            .Should().Equal(("0.00", "15.00"), ("15.00", "0.00"));
    }

    [Fact]
    public async Task Mesmo_valor_do_vigente_nao_grava_auditoria()
    {
        await Alterar(5m);
        var r = await Alterar(5m);

        r.Erro.Should().BeNull();
        r.Estado!.FatorPercentual.Should().Be(5m);
        _auditoria.Eventos.Should().ContainSingle();
    }

    [Theory]
    [InlineData(50.5)]
    [InlineData(-51)]
    [InlineData(3.333)]
    public async Task Valor_invalido_e_recusado_sem_mudar_nada(decimal fator)
    {
        await Alterar(5m);

        var r = await Alterar(fator);

        r.Erro.Should().NotBeNullOrEmpty();
        r.Estado.Should().BeNull();
        Vigente.Fator.Should().Be(5m);
        _auditoria.Eventos.Should().ContainSingle();
    }

    [Fact]
    public async Task O_fator_sobrevive_a_um_restart()
    {
        await Alterar(-7.5m);

        _sp.Dispose();
        _sp = Montar(); // memoria nova, mesmo banco

        Vigente.Fator.Should().Be(-7.5m);
        using var escopo = _sp.CreateScope();
        escopo.ServiceProvider.GetRequiredService<FatorOddsService>().Obter().FatorPercentual.Should().Be(-7.5m);
    }
}
