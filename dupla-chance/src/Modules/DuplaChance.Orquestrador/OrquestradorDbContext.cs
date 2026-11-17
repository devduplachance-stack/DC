using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Orquestrador;

public sealed class OrquestradorDbContext : DbContext
{
    public OrquestradorDbContext(DbContextOptions<OrquestradorDbContext> options) : base(options) { }

    public DbSet<Bilhete> Bilhetes => Set<Bilhete>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var e = b.Entity<Bilhete>();
        e.ToTable("bilhete");
        e.HasKey(x => x.Id);
        e.Property(x => x.Id).ValueGeneratedNever();
        e.Property(x => x.Tipo).HasConversion<string>().HasMaxLength(20); // enum do Shared: grava o nome
        e.Property(x => x.Valor).HasColumnType("numeric(18,2)");
        e.Property(x => x.PremioPotencial).HasColumnType("numeric(18,2)");
        e.Property(x => x.OddTotal).HasColumnType("numeric(18,6)");
        // A idempotencia vive aqui: a mesma requisicao do mesmo cliente nunca vira dois bilhetes.
        e.HasIndex(x => new { x.ClientId, x.RequestId }).IsUnique();
        e.HasIndex(x => x.Status);
        e.HasMany(x => x.Selecoes).WithOne().HasForeignKey(s => s.BilheteId).OnDelete(DeleteBehavior.Cascade);

        var s = b.Entity<BilheteSelecao>();
        s.ToTable("bilhete_selecao");
        s.HasKey(x => x.Id);
        s.Property(x => x.Odd).HasColumnType("numeric(18,6)");
    }
}
