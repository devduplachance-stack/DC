using DuplaChance.Seguranca;
using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Auditoria;

/// <summary>Filtros da trilha. Periodo: De e Ate inclusivos. Limite: maximo de registros devolvidos.</summary>
public sealed record FiltroAuditoria(
    Guid? ClienteId = null,
    AcaoAuditoria? Acao = null,
    DateTimeOffset? De = null,
    DateTimeOffset? Ate = null,
    int Limite = AuditoriaService.LimitePadrao);

/// <summary>Escrita (porta IRegistroAuditoria) e leitura da trilha de auditoria.</summary>
public sealed class AuditoriaService : IRegistroAuditoria
{
    public const int LimitePadrao = 200;
    public const int LimiteMaximo = 1000;

    private readonly AuditoriaDbContext _db;
    public AuditoriaService(AuditoriaDbContext db) => _db = db;

    public void Registrar(EventoAuditoria evento)
    {
        _db.Registros.Add(new RegistroAuditoria(evento));
        _db.SaveChanges();
    }

    /// <summary>Do mais recente ao mais antigo (empate no instante: o inserido por ultimo primeiro).</summary>
    public IReadOnlyList<RegistroAuditoria> Consultar(FiltroAuditoria filtro)
    {
        var q = _db.Registros.AsNoTracking().AsQueryable();
        if (filtro.ClienteId is { } cliente)
            q = q.Where(r => r.ClienteId == cliente);
        if (filtro.Acao is { } acao)
            q = q.Where(r => r.Acao == acao);
        if (filtro.De is { } de)
        {
            var deUtc = de.ToUniversalTime();
            q = q.Where(r => r.Em >= deUtc);
        }
        if (filtro.Ate is { } ate)
        {
            var ateUtc = ate.ToUniversalTime();
            q = q.Where(r => r.Em <= ateUtc);
        }

        return q.OrderByDescending(r => r.Em)
            .ThenByDescending(r => r.Id)
            .Take(Math.Clamp(filtro.Limite, 1, LimiteMaximo))
            .ToList();
    }
}
