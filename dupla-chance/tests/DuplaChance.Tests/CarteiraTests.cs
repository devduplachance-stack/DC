using DuplaChance.Carteira;
using DuplaChance.Shared.Domain;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace DuplaChance.Tests;

// Casos 1 a 6 da tabela da secao 6 de docs/especificacao-livro-caixa.md.
// Cada teste tem o seu banco SQLite em memoria (a conexao fica aberta enquanto o teste roda).
public sealed class CarteiraTests : IDisposable
{
    private readonly SqliteConnection _conexao;
    private readonly CarteiraDbContext _db;
    private readonly WalletService _carteira;
    private readonly ClientId _cliente = new(Guid.NewGuid());

    public CarteiraTests()
    {
        _conexao = new SqliteConnection("DataSource=:memory:");
        _conexao.Open();
        _db = new CarteiraDbContext(
            new DbContextOptionsBuilder<CarteiraDbContext>()
                .UseSqlite(_conexao)
                .ReplaceService<IModelCustomizer, DecimalComoRealNoSqlite>()
                .Options);
        _db.Database.EnsureCreated();
        _carteira = new WalletService(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        _conexao.Dispose();
    }

    // SO NOS TESTES: o provedor SQLite do EF 8 nao traduz Sum() sobre decimal (o SQLite nao tem
    // tipo decimal). Aqui as colunas decimal viram REAL (double) para o SUM rodar no banco.
    // Em producao (Postgres) nada muda: la a coluna segue numeric(18,2) e a soma e exata.
    private sealed class DecimalComoRealNoSqlite : RelationalModelCustomizer
    {
        public DecimalComoRealNoSqlite(ModelCustomizerDependencies dependencies) : base(dependencies) { }

        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            foreach (var propriedade in modelBuilder.Model.GetEntityTypes()
                         .SelectMany(t => t.GetProperties())
                         .Where(p => p.ClrType == typeof(decimal)))
            {
                propriedade.SetProviderClrType(typeof(double));
                propriedade.SetColumnType("REAL");
            }
        }
    }

    private decimal Saldo() => _carteira.SaldoDisponivel(_cliente).Amount;
    private int Lancamentos() => _db.Lancamentos.Count(x => x.ClientId == _cliente.Value);

    [Fact] // caso 1
    public void Conta_nova_tem_saldo_zero_e_nao_tem_credito()
    {
        Saldo().Should().Be(0m);
        _carteira.TemCredito(_cliente, new Money(1m)).Should().BeFalse();
    }

    [Fact] // caso 2
    public void Liberar_500_deixa_saldo_500()
    {
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");

        Saldo().Should().Be(500m);
        _carteira.TemCredito(_cliente, new Money(500m)).Should().BeTrue();
        _carteira.TemCredito(_cliente, new Money(500.01m)).Should().BeFalse();
    }

    [Fact] // caso 3
    public void Aposta_de_100_deixa_saldo_400()
    {
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");

        _carteira.ReservarAposta(_cliente, new Money(100m), "aposta:X");

        Saldo().Should().Be(400m);
    }

    [Fact] // caso 4
    public void Aposta_ganha_com_odd_2_deixa_saldo_600()
    {
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
        _carteira.ReservarAposta(_cliente, new Money(100m), "aposta:X");

        _carteira.CreditarPremio(_cliente, new Money(100m) * 2.0m, "premio:X");

        Saldo().Should().Be(600m);
    }

    [Fact] // caso 5
    public void Aposta_perdida_nao_gera_lancamento_e_saldo_fica_400()
    {
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
        _carteira.ReservarAposta(_cliente, new Money(100m), "aposta:X");

        // Perder nao lanca nada: o -100 da aposta ja saiu e nao volta.

        Saldo().Should().Be(400m);
        Lancamentos().Should().Be(2);
    }

    [Fact] // caso 6
    public void Processar_o_mesmo_premio_duas_vezes_nao_credita_de_novo()
    {
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
        _carteira.ReservarAposta(_cliente, new Money(100m), "aposta:X");
        _carteira.CreditarPremio(_cliente, new Money(200m), "premio:X");

        _carteira.CreditarPremio(_cliente, new Money(200m), "premio:X");

        Saldo().Should().Be(600m);
        Lancamentos().Should().Be(3);
    }

    [Fact] // secao 3: a reserva da aposta tambem e idempotente
    public void Reservar_a_mesma_aposta_duas_vezes_debita_uma_vez_so()
    {
        _carteira.LiberarCredito(_cliente, new Money(500m), "credito:1");
        _carteira.ReservarAposta(_cliente, new Money(100m), "aposta:X");

        _carteira.ReservarAposta(_cliente, new Money(100m), "aposta:X");

        Saldo().Should().Be(400m);
        Lancamentos().Should().Be(2);
    }

    [Fact] // secao 3: o banco rejeita chave repetida (a rede de seguranca por baixo do servico)
    public void Indice_unico_rejeita_chave_de_idempotencia_repetida()
    {
        _carteira.CreditarPremio(_cliente, new Money(200m), "premio:X");

        _db.Lancamentos.Add(new LedgerEntry(_cliente.Value, LedgerType.Premio, 200m, "premio:X"));
        var salvar = () => _db.SaveChanges();

        salvar.Should().Throw<DbUpdateException>();
    }
}
