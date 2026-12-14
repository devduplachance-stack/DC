using DuplaChance.Carteira;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace DuplaChance.Tests;

/// <summary>
/// CarteiraDbContext sobre um SQLite em memoria. A conexao fica aberta enquanto o objeto viver;
/// cada teste cria o seu, entao cada teste tem um banco vazio so dele.
/// </summary>
public sealed class CarteiraDbTeste : IDisposable
{
    private readonly SqliteConnection _conexao;

    public CarteiraDbTeste()
    {
        _conexao = new SqliteConnection("DataSource=:memory:");
        _conexao.Open();
        Db = new CarteiraDbContext(
            new DbContextOptionsBuilder<CarteiraDbContext>()
                .UseSqlite(_conexao)
                .ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>()
                .Options);
        Db.Database.EnsureCreated();
    }

    public CarteiraDbContext Db { get; }

    /// <summary>Outro contexto sobre o mesmo banco (ex.: um escopo de DI por evento, como no app).</summary>
    public CarteiraDbContext NovoContexto() => new(
        new DbContextOptionsBuilder<CarteiraDbContext>()
            .UseSqlite(_conexao)
            .ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>()
            .Options);

    public void Dispose()
    {
        Db.Dispose();
        _conexao.Dispose();
    }
}
