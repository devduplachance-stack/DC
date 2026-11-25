namespace DuplaChance.Carteira;

/// <summary>Acao registrada no log de bloqueio. Gravado como inteiro: nunca renumerar.</summary>
public enum AcaoBloqueio { Bloqueio = 1, Desbloqueio = 2 }

/// <summary>
/// Registro de bloqueio/desbloqueio manual de conta, feito por Gerente/Admin. APPEND-ONLY: so e
/// criado, nunca alterado nem apagado (sem setters publicos nem metodos de mudanca). E o comeco do
/// log de auditoria.
/// </summary>
public sealed class RegistroBloqueio
{
    private RegistroBloqueio() { } // EF

    public RegistroBloqueio(
        Guid clientId, AcaoBloqueio acao, string? motivo, Guid usuarioId,
        EstadoConta estadoAnterior, DateTimeOffset em, string? usuarioEmail = null)
    {
        ClientId = clientId;
        Acao = acao;
        Motivo = motivo;
        UsuarioId = usuarioId;
        UsuarioEmail = usuarioEmail;
        EstadoAnterior = estadoAnterior;
        Em = em;
    }

    public long Id { get; private set; }
    public Guid ClientId { get; private set; }
    public AcaoBloqueio Acao { get; private set; }
    /// <summary>Obrigatorio no bloqueio; opcional no desbloqueio.</summary>
    public string? Motivo { get; private set; }
    /// <summary>Quem fez (usuarioId do token do Gerente/Admin).</summary>
    public Guid UsuarioId { get; private set; }
    /// <summary>E-mail de quem fez, no momento da acao. Null em registros antigos ou token sem a claim.</summary>
    public string? UsuarioEmail { get; private set; }
    /// <summary>Estado da conta antes da acao (Ativa ou Pendente no bloqueio; Bloqueada no desbloqueio).</summary>
    public EstadoConta EstadoAnterior { get; private set; }
    public DateTimeOffset Em { get; private set; }
}
