using DuplaChance.Seguranca;

namespace DuplaChance.Tests;

/// <summary>Porta de auditoria de teste: guarda os eventos em memoria; pode simular falha.</summary>
internal sealed class AuditoriaFalsa : IRegistroAuditoria
{
    public List<EventoAuditoria> Eventos { get; } = new();
    public bool Falhar { get; set; }

    public void Registrar(EventoAuditoria evento)
    {
        if (Falhar)
            throw new InvalidOperationException("banco de auditoria fora do ar");
        Eventos.Add(evento);
    }
}
