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
    ZeragemFechamento = 6   // - zera o saldo restante no fechamento semanal
}

/// <summary>
/// Lancamento do livro-caixa. IMUTAVEL e so de acrescimo (append-only): o saldo e derivado da soma.
/// IdempotencyKey garante que a mesma mensagem processada duas vezes NAO pague em dobro.
/// </summary>
public sealed class LedgerEntry
{
    public long Id { get; init; }
    public Guid ClientId { get; init; }
    public LedgerType Tipo { get; init; }
    public decimal Valor { get; init; }           // + credita, - debita
    public string IdempotencyKey { get; init; } = default!;
    public string? Referencia { get; init; }      // ex.: codigo do bilhete
    public DateTimeOffset CriadoEm { get; init; } = DateTimeOffset.UtcNow;
}
