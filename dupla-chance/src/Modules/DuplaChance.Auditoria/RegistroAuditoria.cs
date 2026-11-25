using System.Text.Json;
using DuplaChance.Seguranca;

namespace DuplaChance.Auditoria;

/// <summary>
/// Linha da trilha de auditoria. IMUTAVEL: sem setters publicos nem metodos de mudanca; o
/// AuditoriaDbContext recusa UPDATE/DELETE e, no Postgres, um trigger da migracao tambem.
/// </summary>
public sealed class RegistroAuditoria
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private RegistroAuditoria() { } // EF

    public RegistroAuditoria(EventoAuditoria e)
    {
        Acao = e.Acao;
        AtorUsuarioId = e.Ator.UsuarioId;
        AtorPerfil = e.Ator.Perfil;
        AtorEmail = e.Ator.Email;
        ClienteId = e.ClienteId;
        BilheteId = e.BilheteId;
        Detalhes = JsonSerializer.Serialize(e.Detalhes, Json);
        // Sempre UTC: a ordenacao e os filtros por periodo comparam instantes no banco.
        Em = e.Em.ToUniversalTime();
    }

    public long Id { get; private set; }
    public AcaoAuditoria Acao { get; private set; }
    public Guid AtorUsuarioId { get; private set; }
    public string AtorPerfil { get; private set; } = null!;
    /// <summary>E-mail do ator no momento da acao. Null em registros antigos ou token sem a claim.</summary>
    public string? AtorEmail { get; private set; }
    public Guid? ClienteId { get; private set; }
    public Guid? BilheteId { get; private set; }
    /// <summary>JSON de um objeto chave -> texto.</summary>
    public string Detalhes { get; private set; } = null!;
    public DateTimeOffset Em { get; private set; }

    public Dictionary<string, string?> LerDetalhes()
        => JsonSerializer.Deserialize<Dictionary<string, string?>>(Detalhes, Json) ?? new();
}
