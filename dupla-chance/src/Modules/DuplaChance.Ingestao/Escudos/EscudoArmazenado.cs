namespace DuplaChance.Ingestao.Escudos;

/// <summary>
/// Linha do cache de escudos. Encontrado=false e o cache negativo (a origem nao tem o escudo): vale
/// por Escudos:TtlNegativoHoras, para nao martelar a origem com time desconhecido.
/// </summary>
public sealed class EscudoArmazenado
{
    /// <summary>Slug do time, ou "liga:{slug}" para badge de liga (ver SlugEscudo).</summary>
    public string Chave { get; set; } = "";
    public string? ContentType { get; set; }
    public byte[]? Bytes { get; set; }
    public bool Encontrado { get; set; }
    public DateTimeOffset AtualizadoEm { get; set; }
}
