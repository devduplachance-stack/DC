namespace DuplaChance.Carteira;

public enum StatusPendencia { Aberta = 1, Quitada = 2, Vencida = 3 } // gravado como inteiro: nunca renumerar

/// <summary>
/// Divida do cliente gerada no fechamento semanal (especificacao, secao 5). Registro SEPARADO do
/// livro-caixa: a carteira zera e a divida fica aqui, contando o prazo de 72h.
/// Aberta -> Quitada (pagou) ou Aberta -> Vencida (bloqueia a conta).
/// </summary>
public sealed class Pendencia
{
    public static readonly TimeSpan PrazoRegularizacao = TimeSpan.FromHours(72);

    private Pendencia() { } // EF

    public Pendencia(Guid clientId, decimal valor, DateTimeOffset criadaEm)
    {
        if (valor <= 0)
            throw new ArgumentOutOfRangeException(nameof(valor), "O valor da pendencia deve ser positivo.");

        ClientId = clientId;
        Valor = valor;
        CriadaEm = criadaEm;
        Prazo = criadaEm + PrazoRegularizacao;
        Status = StatusPendencia.Aberta;
    }

    public long Id { get; private set; }
    public Guid ClientId { get; private set; }
    public decimal Valor { get; private set; }           // sempre positivo: quanto o cliente deve
    public DateTimeOffset CriadaEm { get; private set; }
    public DateTimeOffset Prazo { get; private set; }    // CriadaEm + 72h
    public StatusPendencia Status { get; private set; }

    /// <summary>Verdadeiro se a pendencia segue aberta e o prazo de 72h ja passou.</summary>
    public bool PrazoEstourado(DateTimeOffset agora) => Status == StatusPendencia.Aberta && agora > Prazo;

    /// <summary>Aberta -> Quitada: o gerente registrou o pagamento (Pix recebido).</summary>
    public void Quitar() => Transitar(StatusPendencia.Quitada);

    /// <summary>Aberta -> Vencida: passou o prazo sem pagar.</summary>
    public void Vencer() => Transitar(StatusPendencia.Vencida);

    private void Transitar(StatusPendencia destino)
    {
        if (Status != StatusPendencia.Aberta)
            throw new InvalidOperationException($"Transicao invalida da pendencia: {Status} -> {destino}.");
        Status = destino;
    }
}
