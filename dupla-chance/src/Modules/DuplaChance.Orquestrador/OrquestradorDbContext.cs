using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Orquestrador;

public sealed class OrquestradorDbContext : DbContext
{
    public OrquestradorDbContext(DbContextOptions<OrquestradorDbContext> options) : base(options) { }

    public DbSet<Bilhete> Bilhetes => Set<Bilhete>();
    public DbSet<ResultadoJogo> ResultadosJogo => Set<ResultadoJogo>();
    public DbSet<FechamentoClv> FechamentosClv => Set<FechamentoClv>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var e = b.Entity<Bilhete>();
        e.ToTable("bilhete");
        e.HasKey(x => x.Id);
        e.Property(x => x.Id).ValueGeneratedNever();
        e.Property(x => x.Tipo).HasConversion<string>().HasMaxLength(20); // enum do Shared: grava o nome
        e.Property(x => x.Valor).HasColumnType("numeric(18,2)");
        e.Property(x => x.PremioPotencial).HasColumnType("numeric(18,2)");
        e.Ignore(x => x.ResultadoCasa); // calculado (stake - retorno), nao e coluna
        e.Property(x => x.OddTotal).HasColumnType("numeric(18,6)");
        e.Property(x => x.ValorPago).HasColumnType("numeric(18,2)");
        // Criar Aposta: parametros do modelo de gols (re-precificacao de perna anulada).
        e.Ignore(x => x.ModeloCombinada);
        e.Property(x => x.MargemCombinada).HasColumnType("numeric(9,6)");
        e.Property(x => x.OddBaseCombinada).HasColumnType("numeric(18,6)");
        // A idempotencia vive aqui: a mesma requisicao do mesmo cliente nunca vira dois bilhetes.
        e.HasIndex(x => new { x.ClientId, x.RequestId }).IsUnique();
        e.HasIndex(x => x.Status);
        e.HasMany(x => x.Selecoes).WithOne().HasForeignKey(s => s.BilheteId).OnDelete(DeleteBehavior.Cascade);

        var s = b.Entity<BilheteSelecao>();
        s.ToTable("bilhete_selecao");
        s.HasKey(x => x.Id);
        s.Property(x => x.Odd).HasColumnType("numeric(18,6)");
        s.Property(x => x.Resultado).HasConversion<string>().HasMaxLength(20); // enum do Shared: grava o nome
        s.Property(x => x.FatorDevolucao).HasColumnType("numeric(9,6)");
        s.Ignore(x => x.ResultadoApurado);
        // Liquidacao automatica: selecoes ainda nao apuradas de um jogo.
        s.HasIndex(x => x.FixtureId);
        foreach (var texto in new[] { nameof(BilheteSelecao.Mandante), nameof(BilheteSelecao.Visitante), nameof(BilheteSelecao.Competicao) })
            s.Property(texto).HasMaxLength(200);
        s.Property(x => x.NomeMercado).HasMaxLength(200);
        s.Property(x => x.RotuloSelecao).HasMaxLength(200);
        s.Property(x => x.Linha).HasColumnType("numeric(9,2)");
        // Perna same-game (bloco do Criar aposta dentro de um bilhete de pernas): aditivo, nulavel.
        s.Ignore(x => x.ModeloPerna);
        s.Property(x => x.OddPerna).HasColumnType("numeric(18,6)");
        s.Property(x => x.OddBasePerna).HasColumnType("numeric(18,6)");
        s.Property(x => x.MargemPerna).HasColumnType("numeric(9,6)");
        // CLV / hold teorico (aditivo, nulavel).
        s.Property(x => x.ProbJustaAceite).HasColumnType("numeric(9,6)");
        s.Property(x => x.ProbJustaFechamento).HasColumnType("numeric(9,6)");

        // Resultado final de cada jogo (reconciliacao): um por jogo.
        var r = b.Entity<ResultadoJogo>();
        r.ToTable("resultado_jogo");
        r.HasKey(x => x.JogoId);
        r.Property(x => x.JogoId).HasMaxLength(200);
        r.Property(x => x.Status).HasConversion<string>().HasMaxLength(20); // enum do Shared: grava o nome
        r.Ignore(x => x.ListaMercadosAnulados);
        r.Property(x => x.VencedorDesistencia).HasMaxLength(10);

        // CLV duravel: fechamento (prob. justa do ultimo preco pre-jogo) por selecao, gravado UMA vez no inicio do jogo.
        var f = b.Entity<FechamentoClv>();
        f.ToTable("fechamento_clv");
        f.HasKey(x => x.SelectionId);
        f.Property(x => x.SelectionId).HasMaxLength(200);
        f.Property(x => x.MarketId).HasMaxLength(200);
        f.Property(x => x.FixtureId).HasMaxLength(200);
        f.Property(x => x.ProbJusta).HasColumnType("numeric(9,6)");
        f.HasIndex(x => x.FixtureId);
    }
}
