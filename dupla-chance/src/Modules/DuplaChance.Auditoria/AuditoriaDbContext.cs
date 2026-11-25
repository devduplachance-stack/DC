using DuplaChance.Seguranca;
using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Auditoria;

public sealed class AuditoriaDbContext : DbContext
{
    public AuditoriaDbContext(DbContextOptions<AuditoriaDbContext> options) : base(options) { }

    public DbSet<RegistroAuditoria> Registros => Set<RegistroAuditoria>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var r = b.Entity<RegistroAuditoria>();
        r.ToTable(NomeTabela);
        r.HasKey(x => x.Id);
        r.Property(x => x.AtorPerfil).HasMaxLength(20).IsRequired();
        r.Property(x => x.AtorEmail).HasMaxLength(Ator.TamanhoMaximoEmail);
        r.Property(x => x.Detalhes).IsRequired();
        r.HasIndex(x => x.Em);
        r.HasIndex(x => x.ClienteId);
    }

    public const string NomeTabela = "auditoria_evento";

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        RecusarAlteracoes();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        RecusarAlteracoes();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>So insercao: alterar ou apagar um registro de auditoria e erro de programacao.</summary>
    private void RecusarAlteracoes()
    {
        if (ChangeTracker.Entries<RegistroAuditoria>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("O log de auditoria é só-inserção: registros não podem ser alterados nem apagados.");
    }
}
