using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Carteira;

public sealed class CarteiraDbContext : DbContext
{
    public CarteiraDbContext(DbContextOptions<CarteiraDbContext> options) : base(options) { }

    public DbSet<LedgerEntry> Lancamentos => Set<LedgerEntry>();
    public DbSet<Conta> Contas => Set<Conta>();
    public DbSet<Pendencia> Pendencias => Set<Pendencia>();
    public DbSet<FechamentoSemana> Fechamentos => Set<FechamentoSemana>();
    public DbSet<RegistroBloqueio> Bloqueios => Set<RegistroBloqueio>();
    public DbSet<ControleJogo> ControlesJogo => Set<ControleJogo>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var e = b.Entity<LedgerEntry>();
        e.ToTable("livro_caixa");
        e.HasKey(x => x.Id);
        e.Property(x => x.Valor).HasColumnType("numeric(18,2)");
        // A idempotencia vive aqui: a mesma chave nunca entra duas vezes.
        e.HasIndex(x => x.IdempotencyKey).IsUnique();
        e.HasIndex(x => x.ClientId);

        // Uma conta por cliente: o proprio ClientId e a chave.
        var c = b.Entity<Conta>();
        c.ToTable("conta");
        c.HasKey(x => x.ClientId);
        c.Property(x => x.ClientId).ValueGeneratedNever();

        var p = b.Entity<Pendencia>();
        p.ToTable("pendencia");
        p.HasKey(x => x.Id);
        p.Property(x => x.Valor).HasColumnType("numeric(18,2)");
        p.HasIndex(x => x.ClientId);

        var f = b.Entity<FechamentoSemana>();
        f.ToTable("fechamento_semana");
        f.HasKey(x => x.Id);
        f.Property(x => x.Resultado).HasColumnType("numeric(18,2)");
        f.Property(x => x.APagar).HasColumnType("numeric(18,2)");
        f.Property(x => x.SomaAbertos).HasColumnType("numeric(18,2)");
        // Um fechamento por cliente e corte: e isto que torna o fechamento idempotente.
        f.HasIndex(x => new { x.ClientId, x.Corte }).IsUnique();

        // Log de bloqueio/desbloqueio: append-only (o codigo so insere).
        var r = b.Entity<RegistroBloqueio>();
        r.ToTable("registro_bloqueio");
        r.HasKey(x => x.Id);
        r.Property(x => x.Motivo).HasMaxLength(BloqueioService.TamanhoMaximoMotivo);
        r.Property(x => x.UsuarioEmail).HasMaxLength(Seguranca.Ator.TamanhoMaximoEmail);
        r.HasIndex(x => x.ClientId);

        // Jogo responsavel: um registro por cliente (autoexclusao e limites que ELE definiu).
        var j = b.Entity<ControleJogo>();
        j.ToTable("controle_jogo");
        j.HasKey(x => x.ClientId);
        j.Property(x => x.ClientId).ValueGeneratedNever();
        j.Property(x => x.LimitePorAposta).HasColumnType("numeric(18,2)");
        j.Property(x => x.LimitePerda).HasColumnType("numeric(18,2)");
        j.Property(x => x.PendentePorAposta).HasColumnType("numeric(18,2)");
        j.Property(x => x.PendentePerda).HasColumnType("numeric(18,2)");
    }
}
