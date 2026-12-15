namespace DuplaChance.Api;

/// <summary>
/// Origens do frontend liberadas no CORS (secao "Frontend:Origens"). Aceita array no appsettings
/// (ou Frontend__Origens__0, __1... por env) e tambem uma lista separada por virgula numa env so
/// (Frontend__Origens=https://a.com,https://b.com), que e o formato pratico numa env do Cloud Run.
/// "*" nunca vale (e descartado). Em Development, sem nada configurado, vale http://localhost:3000;
/// fora de Development, sem nada configurado, nenhuma origem e liberada.
/// </summary>
internal static class OrigensFrontend
{
    public const string Secao = "Frontend:Origens";
    public const string PadraoDev = "http://localhost:3000";

    public sealed record Resultado(string[] Origens, bool CuringaDescartado);

    public static Resultado Ler(IConfiguration config, bool desenvolvimento)
    {
        var secao = config.GetSection(Secao);
        var filhos = secao.GetChildren().ToList();
        var brutas = filhos.Count > 0 ? filhos.Select(c => c.Value) : new[] { secao.Value };

        var todas = brutas
            .SelectMany(v => (v ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        var curinga = todas.Any(o => o == "*");
        var origens = todas
            .Where(o => o != "*")
            // O navegador manda a Origin sem barra final; "https://site.com/" nunca casaria.
            .Select(o => o.TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (origens.Length == 0 && desenvolvimento)
            origens = new[] { PadraoDev };
        return new Resultado(origens, curinga);
    }
}
