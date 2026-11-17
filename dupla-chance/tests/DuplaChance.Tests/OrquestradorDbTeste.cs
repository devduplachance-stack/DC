using DuplaChance.Orquestrador;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace DuplaChance.Tests;

/// <summary>
/// OrquestradorDbContext (bilhetes) sobre um SQLite em memoria, no mesmo padrao do CarteiraDbTeste.
/// </summary>
public sealed class OrquestradorDbTeste : IDisposable
{
    private readonly SqliteConnection _conexao;

    public OrquestradorDbTeste()
    {
        _conexao = new SqliteConnection("DataSource=:memory:");
        _conexao.Open();
        Db = new OrquestradorDbContext(
            new DbContextOptionsBuilder<OrquestradorDbContext>()
                .UseSqlite(_conexao)
                .ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>()
                .Options);
        Db.Database.EnsureCreated();
    }

    public OrquestradorDbContext Db { get; }

    public void Dispose()
    {
        Db.Dispose();
        _conexao.Dispose();
    }
}
