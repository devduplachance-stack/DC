using DuplaChance.Shared.Contracts;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>Cobertura do modelo de gols do ultimo ciclo pre-jogo do odds-api.io (singleton; o relatorio de Precificacao le).</summary>
public sealed class CoberturaModeloOddsApiIo : ICoberturaModeloPort
{
    private CoberturaModeloGols? _atual;

    public CoberturaModeloGols? Atual() => Volatile.Read(ref _atual);

    public CoberturaModeloGols Registrar(IReadOnlyCollection<StatusModeloJogo> status, DateTimeOffset em)
    {
        var c = new CoberturaModeloGols(status.Count, status.Count(s => s.Calibrou),
            status.Count(s => s.Motivo == StatusModeloJogo.SemUmXDois), status.Count(s => s.Motivo == StatusModeloJogo.SemLinhaMeia), em);
        Volatile.Write(ref _atual, c);
        return c;
    }
}
