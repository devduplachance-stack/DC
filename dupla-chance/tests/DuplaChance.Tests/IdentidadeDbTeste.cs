using DuplaChance.Identidade;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace DuplaChance.Tests;

/// <summary>
/// IdentidadeDbContext sobre um SQLite em memoria (mesmo esquema do CarteiraDbTeste): cada teste
/// cria o seu, entao cada teste tem um banco vazio so dele, com os indices unicos valendo.
/// </summary>
public sealed class IdentidadeDbTeste : IDisposable
{
    private readonly SqliteConnection _conexao;

    public IdentidadeDbTeste()
    {
        _conexao = new SqliteConnection("DataSource=:memory:");
        _conexao.Open();
        Db = NovoContexto();
        Db.Database.EnsureCreated();
    }

    public IdentidadeDbContext Db { get; }

    /// <summary>Outro contexto sobre o mesmo banco (simula outra requisicao).</summary>
    public IdentidadeDbContext NovoContexto() => new(
        new DbContextOptionsBuilder<IdentidadeDbContext>()
            .UseSqlite(_conexao)
            .ReplaceService<IModelCustomizer, ModeloSqliteDeTeste>()
            .Options);

    public void Dispose()
    {
        Db.Dispose();
        _conexao.Dispose();
    }
}
