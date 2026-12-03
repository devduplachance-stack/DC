using DuplaChance.Identidade;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DuplaChance.Tests;

/// <summary>
/// Chaves do Data Protection no banco da Identidade (como a API faz com Postgres): o segredo TOTP
/// cifrado por um processo continua decifravel por OUTRO processo que so compartilha o banco, que e o
/// que acontece num redeploy. Banco: SQLite em memoria, compartilhado pelos dois "processos".
/// </summary>
public sealed class ChavesDataProtectionTests : IDisposable
{
    private readonly SqliteConnection _conexao = new("DataSource=:memory:");

    public ChavesDataProtectionTests()
    {
        _conexao.Open();
        using var db = new IdentidadeDbContext(Opcoes());
        db.Database.EnsureCreated();
    }

    public void Dispose() => _conexao.Dispose();

    private DbContextOptions<IdentidadeDbContext> Opcoes() => new DbContextOptionsBuilder<IdentidadeDbContext>()
        .UseSqlite(_conexao)
        .ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>()
        .Options;

    /// <summary>Um "processo" da API: container de DI proprio, com a mesma configuracao do IdentidadeModule.</summary>
    private ServiceProvider Processo()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<IdentidadeDbContext>(o => o
            .UseSqlite(_conexao)
            .ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>());
        services.AddDataProtection()
            .SetApplicationName(IdentidadeModule.NomeAplicacaoDataProtection)
            .PersistKeysToDbContext<IdentidadeDbContext>();
        services.AddSingleton<ProtecaoSegredoTotp>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Segredo_cifrado_antes_do_redeploy_decifra_depois()
    {
        string cifrado;
        using (var antes = Processo())
            cifrado = antes.GetRequiredService<ProtecaoSegredoTotp>().Proteger("JBSWY3DPEHPK3PXP");

        using var depois = Processo();

        depois.GetRequiredService<ProtecaoSegredoTotp>().Revelar(cifrado).Should().Be("JBSWY3DPEHPK3PXP");
    }

    [Fact]
    public void A_chave_fica_gravada_na_tabela_da_Identidade()
    {
        using (var p = Processo())
            p.GetRequiredService<ProtecaoSegredoTotp>().Proteger("segredo");

        using var db = new IdentidadeDbContext(Opcoes());
        db.DataProtectionKeys.Should().ContainSingle().Which.Xml.Should().Contain("<key ");
    }

    [Fact]
    public void Sem_as_chaves_do_banco_o_segredo_nao_decifra()
    {
        // Controle: outro key ring (o que acontecia no container sem persistencia) nao abre o texto.
        string cifrado;
        using (var p = Processo())
            cifrado = p.GetRequiredService<ProtecaoSegredoTotp>().Proteger("segredo");

        ProtecaoSegredoTotp.EmMemoria.Revelar(cifrado).Should().BeNull();
    }
}
