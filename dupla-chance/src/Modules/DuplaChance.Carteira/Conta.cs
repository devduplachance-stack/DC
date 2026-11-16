namespace DuplaChance.Carteira;

/// <summary>
/// Estados da conta (especificacao, secao 4). Ativa e Pendente podem apostar; Bloqueada nao.
/// </summary>
public enum EstadoConta { Ativa = 1, Pendente = 2, Bloqueada = 3 } // gravado como inteiro: nunca renumerar

/// <summary>
/// Conta do cliente: guarda so o estado. O saldo NAO vive aqui, ele e derivado do livro-caixa.
/// As transicoes validas sao as da secao 4; qualquer outra lanca InvalidOperationException.
/// </summary>
public sealed class Conta
{
    private Conta() { } // EF

    public Conta(Guid clientId, DateTimeOffset criadaEm)
    {
        ClientId = clientId;
        Estado = EstadoConta.Ativa;
        CriadaEm = criadaEm;
    }

    public Guid ClientId { get; private set; }
    public EstadoConta Estado { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }

    public bool PodeApostar => Estado != EstadoConta.Bloqueada;

    /// <summary>Ativa -> Pendente: no fechamento, o cliente ficou devendo.</summary>
    public void MarcarPendente() => Transitar(EstadoConta.Pendente, EstadoConta.Ativa);

    /// <summary>Pendente -> Ativa: o gerente registrou o pagamento dentro das 72h.</summary>
    public void Regularizar() => Transitar(EstadoConta.Ativa, EstadoConta.Pendente);

    /// <summary>
    /// Ativa/Pendente -> Bloqueada: passou das 72h sem pagar, ou bloqueio manual do gerente.
    /// </summary>
    public void Bloquear() => Transitar(EstadoConta.Bloqueada, EstadoConta.Ativa, EstadoConta.Pendente);

    /// <summary>Bloqueada -> Ativa: o gerente libera, apos o acerto.</summary>
    public void Liberar() => Transitar(EstadoConta.Ativa, EstadoConta.Bloqueada);

    private void Transitar(EstadoConta destino, params EstadoConta[] origensValidas)
    {
        if (!origensValidas.Contains(Estado))
            throw new InvalidOperationException($"Transicao invalida da conta: {Estado} -> {destino}.");
        Estado = destino;
    }
}
