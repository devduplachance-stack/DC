namespace DuplaChance.Ingestao.Escudos;

/// <summary>Imagem do escudo pronta para servir.</summary>
public sealed record EscudoResolvido(byte[] Bytes, string ContentType);

/// <summary>
/// Origem dos escudos (trocavel; padrao TheSportsDB). So busca e baixa: quem guarda e o CacheEscudos.
/// Null = a origem nao tem o escudo (vira cache negativo). Falha passageira (limite de requisicoes,
/// 5xx, timeout) LANCA EscudoOrigemIndisponivelException, para nao virar cache negativo.
/// </summary>
public interface IFonteEscudo
{
    Task<EscudoResolvido?> ResolverAsync(string nomeTime, string? liga, CancellationToken ct);
}

/// <summary>
/// Origem dos badges de LIGA (mesmo contrato do IFonteEscudo: null = nao tem; falha passageira lanca
/// EscudoOrigemIndisponivelException). BadgeUrlOverride, se houver, e baixada direto; senao
/// IdTheSportsDb evita a busca por nome.
/// </summary>
public interface IFonteEscudoLiga
{
    Task<EscudoResolvido?> ResolverLigaAsync(LigaParaEscudo liga, CancellationToken ct);
}

/// <summary>A origem nao respondeu agora (429, 5xx, timeout, JSON inesperado). Tentar de novo depois.</summary>
public sealed class EscudoOrigemIndisponivelException : Exception
{
    public EscudoOrigemIndisponivelException(string mensagem, Exception? interna = null) : base(mensagem, interna) { }
}
