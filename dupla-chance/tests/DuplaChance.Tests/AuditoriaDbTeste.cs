using DuplaChance.Auditoria;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace DuplaChance.Tests;

/// <summary>AuditoriaDbContext sobre um SQLite em memoria (mesmo esquema dos outros *DbTeste).</summary>
public sealed class AuditoriaDbTeste : IDisposable
{
    private readonly SqliteConnection _conexao;

    public AuditoriaDbTeste()
    {
        _conexao = new SqliteConnection("DataSource=:memory:");
        _conexao.Open();
        Db = NovoContexto();
        Db.Database.EnsureCreated();
    }

    public AuditoriaDbContext Db { get; }

    public AuditoriaDbContext NovoContexto() => new(
        new DbContextOptionsBuilder<AuditoriaDbContext>()
            .UseSqlite(_conexao)
            .ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>()
            .Options);

    public void Dispose()
    {
        Db.Dispose();
        _conexao.Dispose();
    }
}
