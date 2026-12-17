using DuplaChance.Orquestrador;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace DuplaChance.Tests;

#pragma warning disable EF1001 // API interna do EF (diferenciador de modelo): so para conferir migracao em teste

// Os testes usam EnsureCreated (SQLite); em producao vale o Migrate() no Postgres. Este teste garante que o
// snapshot das migracoes bate com o modelo real (Npgsql, sem conectar): migracao escrita a mao ou esquecida falha aqui.
public sealed class MigracoesOrquestradorTests
{
    [Fact]
    public void Snapshot_das_migracoes_bate_com_o_modelo_e_inclui_a_liquidacao_externa()
    {
        var opcoes = new DbContextOptionsBuilder<OrquestradorDbContext>().UseNpgsql("Host=nao-conecta").Options;
        using var db = new OrquestradorDbContext(opcoes);

        var snapshot = db.GetService<IMigrationsAssembly>().ModelSnapshot!.Model;
        if (snapshot is IMutableModel mutavel) snapshot = mutavel.FinalizeModel();
        snapshot = db.GetService<IModelRuntimeInitializer>().Initialize(snapshot, designTime: true, validationLogger: null);
        var atual = db.GetService<IDesignTimeModel>().Model;

        db.GetService<IMigrationsModelDiffer>().GetDifferences(snapshot.GetRelationalModel(), atual.GetRelationalModel())
            .Should().BeEmpty("toda mudanca de modelo precisa de migracao");
        db.Database.GetMigrations().Should().Contain(m => m.EndsWith("_LiquidacaoExternaPersistida"))
            .And.Contain(m => m.EndsWith("_CriarAposta"))
            .And.Contain(m => m.EndsWith("_PernasSameGame"))
            .And.Contain(m => m.EndsWith("_ClvSelecoes"))
            .And.Contain(m => m.EndsWith("_FechamentoClv"))
            .And.Contain(m => m.EndsWith("_IntervaloResultadoJogo"));
    }
}
