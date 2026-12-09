using DuplaChance.Seguranca;
using Microsoft.EntityFrameworkCore;

namespace DuplaChance.BackOffice;

/// <summary>
/// Configuracao das odds (linha unica, Id = 1). Sem linha = fator padrao (0%). A trilha de quem mudou
/// e de qual valor fica na Auditoria; aqui so o valor vigente e a ultima alteracao, para a tela.
/// </summary>
public sealed class ConfigOdds
{
    public const int IdUnico = 1;

    private ConfigOdds() { } // EF

    public ConfigOdds(decimal fatorPercentual, DateTimeOffset em, string? por)
    {
        Id = IdUnico;
        Alterar(fatorPercentual, em, por);
    }

    public int Id { get; private set; }
    public decimal FatorPercentual { get; private set; }
    public DateTimeOffset AtualizadoEm { get; private set; }
    /// <summary>E-mail de quem alterou por ultimo (pode faltar se o token nao tinha a claim).</summary>
    public string? AtualizadoPor { get; private set; }

    public void Alterar(decimal fatorPercentual, DateTimeOffset em, string? por)
    {
        FatorPercentual = fatorPercentual;
        AtualizadoEm = em.ToUniversalTime();
        AtualizadoPor = por;
    }
}

public sealed class BackOfficeDbContext : DbContext
{
    public BackOfficeDbContext(DbContextOptions<BackOfficeDbContext> options) : base(options) { }

    public DbSet<ConfigOdds> ConfigOdds => Set<ConfigOdds>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var c = b.Entity<ConfigOdds>();
        c.ToTable("config_odds", t =>
        {
            // A faixa tambem travada no banco: nem um UPDATE manual sai dela, e so existe a linha 1.
            t.HasCheckConstraint("ck_config_odds_faixa", "\"FatorPercentual\" >= -50 AND \"FatorPercentual\" <= 50");
            t.HasCheckConstraint("ck_config_odds_linha_unica", "\"Id\" = 1");
        });
        c.HasKey(x => x.Id);
        c.Property(x => x.Id).ValueGeneratedNever();
        c.Property(x => x.FatorPercentual).HasPrecision(5, 2);
        c.Property(x => x.AtualizadoPor).HasMaxLength(Ator.TamanhoMaximoEmail);
    }
}
