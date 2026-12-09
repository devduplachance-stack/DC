using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;

namespace DuplaChance.Ingestao.Escudos;

/// <summary>
/// Chave do escudo: slug do nome do time (minusculo, sem acento, hifens). "Atlético-MG" -> "atletico-mg",
/// "São Paulo" -> "sao-paulo". E o que vai na URL /api/escudos/{chave} que os feeds emitem.
/// </summary>
public static partial class SlugEscudo
{
    public const string PrefixoUrl = "/api/escudos/";
    public const string PrefixoUrlLiga = "/api/escudos/liga/";

    /// <summary>Namespace das ligas no cache (escudo_cache.chave = "liga:{slug}"): nao colide com time.</summary>
    public const string PrefixoChaveLiga = "liga:";
    public const int TamanhoMaximo = 80;

    // Tabela propria em vez de string.Normalize(FormD): o projeto roda com InvariantGlobalization, e
    // nesse modo o .NET nao decompoe acentos ("São" viraria "s-o"). Cobre o latim dos nomes de times.
    private static readonly FrozenDictionary<char, string> SemAcento = new Dictionary<char, string>
    {
        ["à"[0]] = "a", ["á"[0]] = "a", ["â"[0]] = "a", ["ã"[0]] = "a", ["ä"[0]] = "a", ["å"[0]] = "a", ["ā"[0]] = "a", ["ą"[0]] = "a",
        ["ç"[0]] = "c", ["ć"[0]] = "c", ["č"[0]] = "c",
        ["ď"[0]] = "d", ["đ"[0]] = "d",
        ["è"[0]] = "e", ["é"[0]] = "e", ["ê"[0]] = "e", ["ë"[0]] = "e", ["ē"[0]] = "e", ["ę"[0]] = "e", ["ě"[0]] = "e",
        ["ğ"[0]] = "g",
        ["ì"[0]] = "i", ["í"[0]] = "i", ["î"[0]] = "i", ["ï"[0]] = "i", ["ī"[0]] = "i", ["ı"[0]] = "i",
        ["ł"[0]] = "l",
        ["ñ"[0]] = "n", ["ń"[0]] = "n", ["ň"[0]] = "n",
        ["ò"[0]] = "o", ["ó"[0]] = "o", ["ô"[0]] = "o", ["õ"[0]] = "o", ["ö"[0]] = "o", ["ø"[0]] = "o", ["ō"[0]] = "o", ["ő"[0]] = "o",
        ["ř"[0]] = "r",
        ["ś"[0]] = "s", ["š"[0]] = "s", ["ş"[0]] = "s", ["ß"[0]] = "ss",
        ["ť"[0]] = "t", ["ţ"[0]] = "t",
        ["ù"[0]] = "u", ["ú"[0]] = "u", ["û"[0]] = "u", ["ü"[0]] = "u", ["ū"[0]] = "u", ["ů"[0]] = "u", ["ű"[0]] = "u",
        ["ý"[0]] = "y", ["ÿ"[0]] = "y",
        ["ź"[0]] = "z", ["ż"[0]] = "z", ["ž"[0]] = "z",
        ["æ"[0]] = "ae", ["œ"[0]] = "oe",
    }.ToFrozenDictionary();

    public static string Slug(string texto)
    {
        var sb = new StringBuilder(texto.Length);
        foreach (var original in texto.Trim())
        {
            var c = char.ToLowerInvariant(original);
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (SemAcento.TryGetValue(c, out var troca)) sb.Append(troca);
            else sb.Append('-');
        }
        var slug = Hifens().Replace(sb.ToString(), "-").Trim('-');
        return slug.Length <= TamanhoMaximo ? slug : slug[..TamanhoMaximo].TrimEnd('-');
    }

    /// <summary>URL relativa do escudo do time (servida pela propria API); null sem nome.</summary>
    public static string? Url(string? nomeTime)
    {
        if (string.IsNullOrWhiteSpace(nomeTime)) return null;
        var slug = Slug(nomeTime);
        return slug.Length == 0 ? null : PrefixoUrl + slug;
    }

    /// <summary>URL relativa do badge da liga (servida pela propria API); null sem slug valido.</summary>
    public static string? UrlLiga(string? slugLiga) => Valida(slugLiga) ? PrefixoUrlLiga + slugLiga : null;

    /// <summary>Chave do cache para o badge da liga.</summary>
    public static string ChaveLiga(string slugLiga) => PrefixoChaveLiga + slugLiga;

    /// <summary>Chave no formato de slug (o que Slug produziria)? Barra tudo o mais antes de tocar cache/origem.</summary>
    public static bool Valida(string? chave)
        => chave is { Length: > 0 and <= TamanhoMaximo } && Formato().IsMatch(chave);

    [GeneratedRegex("-{2,}")]
    private static partial Regex Hifens();

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex Formato();
}
