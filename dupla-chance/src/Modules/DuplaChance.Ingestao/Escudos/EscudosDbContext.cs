using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Ingestao.Escudos;

/// <summary>Cache de escudos do modulo de Ingestao (tabela escudo_cache, no mesmo banco dos outros modulos).</summary>
public sealed class EscudosDbContext : DbContext
{
    public const string NomeTabela = "escudo_cache";

    public EscudosDbContext(DbContextOptions<EscudosDbContext> options) : base(options) { }

    public DbSet<EscudoArmazenado> Escudos => Set<EscudoArmazenado>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var e = b.Entity<EscudoArmazenado>();
        e.ToTable(NomeTabela);
        e.HasKey(x => x.Chave);
        e.Property(x => x.Chave).HasMaxLength(SlugEscudo.TamanhoMaximo);
        e.Property(x => x.ContentType).HasMaxLength(100);
    }
}
