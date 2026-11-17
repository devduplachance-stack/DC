using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace DuplaChance.Tests;

/// <summary>
/// SO NOS TESTES: ajusta o modelo para o SQLite, que nao tem tipo decimal nem tipo de data.
/// - decimal vira REAL (double), para o SUM rodar no banco;
/// - DateTimeOffset vira inteiro, para as comparacoes de data (maior/menor) rodarem no banco.
/// Em producao (Postgres) nada muda: numeric(18,2) e timestamp with time zone.
/// </summary>
internal sealed class ModeloSqliteDeTeste : RelationalModelCustomizer
{
    public ModeloSqliteDeTeste(ModelCustomizerDependencies dependencies) : base(dependencies) { }

    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        foreach (var propriedade in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties()))
        {
            if (propriedade.ClrType == typeof(decimal))
            {
                propriedade.SetProviderClrType(typeof(double));
                propriedade.SetColumnType("REAL");
            }
            else if (propriedade.ClrType == typeof(DateTimeOffset) || propriedade.ClrType == typeof(DateTimeOffset?))
            {
                propriedade.SetValueConverter(new DateTimeOffsetToBinaryConverter());
            }
        }
    }
}
