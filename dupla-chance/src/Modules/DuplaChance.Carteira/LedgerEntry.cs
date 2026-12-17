using DuplaChance.Shared.Domain;

namespace DuplaChance.Carteira;

/// <summary>
/// Tipos de lancamento do livro-caixa (especificacao, secao 2). O sinal vai no Valor do lancamento.
/// </summary>
public enum LedgerType
{
    // Valores explicitos: sao gravados no banco como inteiro. Nunca renumerar nem reaproveitar.
    CreditoLiberado = 1,    // + o gerente libera credito para o cliente
    Aposta = 2,             // - aposta aceita (reserva o valor na hora)
    Premio = 3,             // + aposta ganha liquidada
    Estorno = 4,            // + ou - reapuracao ou correcao de resultado
    AjusteGerente = 5,      // + ou - correcao manual registrada, com motivo
    ZeragemFechamento = 6,  // - zera o saldo restante no fechamento semanal
    ApostaDevolvida = 7,    // + SO void integral (jogo anulado, push total): o stake inteiro volta
    Liquidacao = 8,         // + retorno parcial sem ser void integral (ex.: meia-derrota): volta uma fracao do stake
    Cashout = 9             // + o cliente encerrou a aposta antes da liquidacao, pelo valor ofertado pela casa
}

/// <summary>
/// Lancamento do livro-caixa. IMUTAVEL e so de acrescimo (append-only): o saldo e derivado da soma.
/// IdempotencyKey garante que a mesma mensagem processada duas vezes NAO pague em dobro.
/// </summary>
public sealed class LedgerEntry
{
    private LedgerEntry() { } // EF

    /// <summary>
    /// Unico jeito de criar um lancamento: o Tipo e obrigatorio e tem de ser um LedgerType valido
    /// (nunca o valor 0).
    /// </summary>
    /// <param name="criadoEm">
    /// Instante do lancamento. O fechamento semanal so soma o que tem CriadoEm ate o corte, entao
    /// quem lanca deve informar o instante; sem ele, vale o relogio do sistema.
    /// </param>
    public LedgerEntry(
        Guid clientId, LedgerType tipo, decimal valor, string idempotencyKey,
        string? referencia = null, DateTimeOffset? criadoEm = null)
    {
        if (!Enum.IsDefined(tipo))
            throw new ArgumentOutOfRangeException(nameof(tipo), tipo, "Tipo de lancamento invalido.");
        if (valor == 0m)
            throw new ArgumentOutOfRangeException(nameof(valor), "O valor do lancamento nao pode ser zero.");
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new ArgumentException("A chave de idempotencia e obrigatoria.", nameof(idempotencyKey));

        ClientId = clientId;
        Tipo = tipo;
        Valor = valor;
        IdempotencyKey = idempotencyKey;
        Referencia = referencia;
        CriadoEm = (criadoEm ?? DateTimeOffset.UtcNow).ToUniversalTime();
    }

    public long Id { get; private set; }
    public Guid ClientId { get; private set; }
    public LedgerType Tipo { get; private set; }
    public decimal Valor { get; private set; }           // + credita, - debita
    public string IdempotencyKey { get; private set; } = default!;
    public string? Referencia { get; private set; }      // ex.: codigo do bilhete
    public DateTimeOffset CriadoEm { get; private set; }
}
