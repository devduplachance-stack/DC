using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace DuplaChance.Api;

/// <summary>
/// Marca como obrigatoria toda propriedade que nao aceita null no C#. Junto com
/// SupportNonNullableReferenceTypes (string vs string?) e UseAllOfToExtendReferenceSchemas
/// (objeto aninhado anulavel), o schema reflete exatamente o que o JSON sempre traz, e os
/// tipos gerados no frontend deixam de ter tudo opcional.
/// </summary>
internal sealed class NulabilidadeNoSchema : ISchemaFilter
{
    public void Apply(OpenApiSchema schema, SchemaFilterContext context)
    {
        if (schema.Properties is null)
            return;

        foreach (var (nome, propriedade) in schema.Properties)
        {
            if (!propriedade.Nullable)
                schema.Required.Add(nome);
        }
    }
}
