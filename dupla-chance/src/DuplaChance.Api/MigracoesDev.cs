using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Api;

/// <summary>
/// Aplica no startup as migracoes pendentes dos 6 contextos (Postgres, Banco:EmMemoria = false):
/// <list type="bullet">
/// <item>Development: sempre, para o dev nao depender do dotnet-ef (comportamento de antes).</item>
/// <item>Fora de Development: SO com a env explicita APLICAR_MIGRACOES=true. Feito para o deploy de
/// teste com UMA instancia (Cloud Run, min=max=1). Desligada, a API nao toca no schema e so registra no log.</item>
/// </list>
/// Producao com varias instancias NAO deve migrar no startup (duas instancias migrando ao mesmo tempo
/// disputam o schema): la as migracoes rodam num job separado antes do deploy (ex.: migrations bundle
/// do EF, "dotnet ef migrations bundle", executado uma vez por release), com APLICAR_MIGRACOES desligada.
/// Roda antes dos IHostedService (ex.: SemeadorDev da Identidade), que ja encontram as tabelas.
/// </summary>
internal static class MigracoesDev
{
    /// <summary>Env (ou chave de config) que liga as migracoes no startup fora de Development.</summary>
    public const string ChaveAplicar = "APLICAR_MIGRACOES";

    public static void Aplicar(WebApplication app)
    {
        if (app.Configuration.GetValue<bool>("Banco:EmMemoria"))
            return;

        var dev = app.Environment.IsDevelopment();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MigracoesDev));
        var rotulo = dev ? "dev" : app.Environment.EnvironmentName;

        if (!dev && !app.Configuration.GetValue<bool>(ChaveAplicar))
        {
            log.LogInformation("Migracoes ({Ambiente}): nao aplicadas no startup ({Chave} desligada).", rotulo, ChaveAplicar);
            return;
        }

        if (!dev)
            log.LogWarning("Migracoes ({Ambiente}): {Chave}=true, aplicando no startup (so para instancia unica).", rotulo, ChaveAplicar);

        using var escopo = app.Services.CreateScope();
        var sp = escopo.ServiceProvider;

        // Cada modulo tem o proprio DbContext e as proprias migracoes, todos no mesmo banco.
        Migrar(sp.GetRequiredService<DuplaChance.Identidade.IdentidadeDbContext>(), log, rotulo, dev);
        Migrar(sp.GetRequiredService<DuplaChance.Auditoria.AuditoriaDbContext>(), log, rotulo, dev);
        Migrar(sp.GetRequiredService<DuplaChance.Carteira.CarteiraDbContext>(), log, rotulo, dev);
        Migrar(sp.GetRequiredService<DuplaChance.Orquestrador.OrquestradorDbContext>(), log, rotulo, dev);
        Migrar(sp.GetRequiredService<DuplaChance.Ingestao.Escudos.EscudosDbContext>(), log, rotulo, dev);
        Migrar(sp.GetRequiredService<DuplaChance.BackOffice.BackOfficeDbContext>(), log, rotulo, dev);
    }

    private static void Migrar(DbContext db, ILogger log, string rotulo, bool dev)
    {
        var nome = db.GetType().Name;
        try
        {
            var pendentes = db.Database.GetPendingMigrations().ToList();
            if (pendentes.Count == 0)
            {
                log.LogInformation("Migracoes ({Ambiente}): {Contexto} em dia", rotulo, nome);
                return;
            }
            log.LogInformation("Migracoes ({Ambiente}): {Contexto} vai aplicar {Qtd}: {Migracoes}",
                rotulo, nome, pendentes.Count, string.Join(", ", pendentes));
            db.Database.Migrate();
            log.LogInformation("Migracoes ({Ambiente}): {Contexto} aplicou {Qtd}", rotulo, nome, pendentes.Count);
        }
        catch (Exception ex)
        {
            // Falha cedo e com mensagem clara: sem banco, a API nao sobe pela metade.
            var dica = dev
                ? "Suba com 'docker compose up -d --wait postgres' ou rode com Banco:EmMemoria = true."
                : "Confira a env ConnectionStrings__Postgres e se o banco aceita conexoes.";
            throw new InvalidOperationException(
                $"Migracoes ({rotulo}): falha ao migrar {nome}. O Postgres de ConnectionStrings:Postgres esta no ar? {dica}", ex);
        }
    }
}
