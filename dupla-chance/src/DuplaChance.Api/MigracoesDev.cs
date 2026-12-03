using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Api;

/// <summary>
/// SO EM DEVELOPMENT + POSTGRES (Banco:EmMemoria = false): aplica no startup as migracoes pendentes
/// dos 4 contextos, para o dev nao depender do dotnet-ef. Em producao nao faz nada: la as migracoes
/// sao aplicadas fora da API (script/bundle revisado), nunca por varias instancias ao mesmo tempo.
/// Roda antes dos IHostedService (ex.: SemeadorDev da Identidade), que ja encontram as tabelas.
/// </summary>
internal static class MigracoesDev
{
    public static void Aplicar(WebApplication app)
    {
        if (!app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Banco:EmMemoria"))
            return;

        using var escopo = app.Services.CreateScope();
        var sp = escopo.ServiceProvider;
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MigracoesDev));

        // Cada modulo tem o proprio DbContext e as proprias migracoes, todos no mesmo banco.
        Migrar(sp.GetRequiredService<DuplaChance.Identidade.IdentidadeDbContext>(), log);
        Migrar(sp.GetRequiredService<DuplaChance.Auditoria.AuditoriaDbContext>(), log);
        Migrar(sp.GetRequiredService<DuplaChance.Carteira.CarteiraDbContext>(), log);
        Migrar(sp.GetRequiredService<DuplaChance.Orquestrador.OrquestradorDbContext>(), log);
    }

    private static void Migrar(DbContext db, ILogger log)
    {
        var nome = db.GetType().Name;
        try
        {
            var pendentes = db.Database.GetPendingMigrations().ToList();
            if (pendentes.Count == 0)
            {
                log.LogInformation("Migracoes (dev): {Contexto} em dia", nome);
                return;
            }
            db.Database.Migrate();
            log.LogInformation("Migracoes (dev): {Contexto} aplicou {Qtd}: {Migracoes}",
                nome, pendentes.Count, string.Join(", ", pendentes));
        }
        catch (Exception ex)
        {
            // Falha cedo e com mensagem clara: o caso comum e o Postgres do docker-compose fora do ar.
            throw new InvalidOperationException(
                $"Migracoes (dev): falha ao migrar {nome}. O Postgres de ConnectionStrings:Postgres esta no ar? " +
                "Suba com 'docker compose up -d --wait postgres' ou rode com Banco:EmMemoria = true.", ex);
        }
    }
}
