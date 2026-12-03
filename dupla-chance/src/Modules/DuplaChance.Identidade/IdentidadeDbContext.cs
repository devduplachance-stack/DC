using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Identidade;

/// <summary>
/// Banco da Identidade. Tambem guarda as chaves do Data Protection (IDataProtectionKeyContext): sao
/// elas que cifram o segredo TOTP desta mesma tabela de usuarios, e com Postgres precisam sobreviver a
/// redeploys (ver IdentidadeModule).
/// </summary>
public sealed class IdentidadeDbContext : DbContext, IDataProtectionKeyContext
{
    public IdentidadeDbContext(DbContextOptions<IdentidadeDbContext> options) : base(options) { }

    public DbSet<Usuario> Usuarios => Set<Usuario>();
    public DbSet<PerfilCliente> PerfisCliente => Set<PerfilCliente>();
    public DbSet<CodigoRecuperacao> CodigosRecuperacao => Set<CodigoRecuperacao>();

    /// <summary>Chaves do Data Protection (XML de cada chave). So o Data Protection le e grava.</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<DataProtectionKey>().ToTable("data_protection_keys");

        var u = b.Entity<Usuario>();
        u.ToTable("usuario");
        u.HasKey(x => x.Id);
        u.Property(x => x.Id).ValueGeneratedNever();
        u.Property(x => x.Login).HasMaxLength(254).IsRequired();
        u.Property(x => x.SenhaHash).IsRequired();
        u.HasIndex(x => x.Login).IsUnique();
        // Cifrado pelo Data Protection (bem maior que o base32 de 32 caracteres).
        u.Property(x => x.TotpSegredo).HasMaxLength(512);

        // Codigos de recuperacao do 2FA: so o hash (SHA-256 hex) de cada um.
        var r = b.Entity<CodigoRecuperacao>();
        r.ToTable("codigo_recuperacao");
        r.HasKey(x => x.Id);
        r.Property(x => x.Hash).HasMaxLength(64).IsFixedLength().IsRequired();
        r.HasOne<Usuario>().WithMany().HasForeignKey(x => x.UsuarioId).OnDelete(DeleteBehavior.Cascade);
        r.HasIndex(x => x.UsuarioId);

        var c = b.Entity<PerfilCliente>();
        c.ToTable("perfil_cliente");
        c.HasKey(x => x.UsuarioId);
        c.HasOne<Usuario>().WithOne().HasForeignKey<PerfilCliente>(x => x.UsuarioId).OnDelete(DeleteBehavior.Restrict);
        c.Property(x => x.Nome).HasMaxLength(200).IsRequired();
        c.Property(x => x.Cpf).HasMaxLength(11).IsFixedLength().IsRequired();
        c.Property(x => x.ChavePix).HasMaxLength(140).IsRequired();
        c.HasIndex(x => x.Cpf).IsUnique();
        c.HasIndex(x => x.ClientId).IsUnique();
    }
}
