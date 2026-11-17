using System.Security.Cryptography;
using System.Text;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Orquestrador;

// Gravado como inteiro: nunca renumerar.
public enum StatusBilhete { Aberto = 1, Ganho = 2, Perdido = 3 }

/// <summary>
/// Bilhete aceito. Guarda o que o cliente apostou e a odd total travada no aceite.
/// O valor ja foi reservado no livro-caixa com a chave "aposta:&lt;Id&gt;".
/// </summary>
public sealed class Bilhete
{
    private Bilhete() { } // EF

    public Bilhete(
        Guid id, Guid clientId, string requestId, BetType tipo, decimal valor, decimal oddTotal,
        decimal premioPotencial, bool mesaDeRisco, string? motivoRisco, DateTimeOffset criadoEm,
        IEnumerable<BilheteSelecao> selecoes)
    {
        Id = id;
        ClientId = clientId;
        RequestId = requestId;
        Tipo = tipo;
        Valor = valor;
        OddTotal = oddTotal;
        PremioPotencial = premioPotencial;
        MesaDeRisco = mesaDeRisco;
        MotivoRisco = motivoRisco;
        CriadoEm = criadoEm;
        Status = StatusBilhete.Aberto;
        Selecoes = selecoes.ToList();
    }

    public Guid Id { get; private set; }
    public Guid ClientId { get; private set; }
    public string RequestId { get; private set; } = default!;   // idempotencia: unico por cliente
    public BetType Tipo { get; private set; }
    public StatusBilhete Status { get; private set; }
    public decimal Valor { get; private set; }
    public decimal OddTotal { get; private set; }
    public decimal PremioPotencial { get; private set; }        // Valor x OddTotal, em centavos
    public bool MesaDeRisco { get; private set; }               // aceito, mas marcado para a mesa de risco
    public string? MotivoRisco { get; private set; }
    public DateTimeOffset CriadoEm { get; private set; }
    public DateTimeOffset? LiquidadoEm { get; private set; }    // nulo enquanto o bilhete esta Aberto
    public List<BilheteSelecao> Selecoes { get; private set; } = new();

    /// <summary>Aberto -> Ganho. O premio e creditado por quem liquida (LiquidacaoService).</summary>
    public void MarcarGanho(DateTimeOffset agora) => Liquidar(StatusBilhete.Ganho, agora);

    /// <summary>Aberto -> Perdido. Nao gera lancamento: o valor da aposta ja saiu no aceite.</summary>
    public void MarcarPerdido(DateTimeOffset agora) => Liquidar(StatusBilhete.Perdido, agora);

    private void Liquidar(StatusBilhete destino, DateTimeOffset agora)
    {
        if (Status != StatusBilhete.Aberto)
            throw new InvalidOperationException($"Bilhete ja liquidado: {Status} -> {destino}.");
        Status = destino;
        LiquidadoEm = agora;
    }

    /// <summary>
    /// Id do bilhete derivado do cliente + identificador da requisicao. A mesma requisicao sempre
    /// da o mesmo Id, entao a chave "aposta:&lt;Id&gt;" da reserva tambem se repete e a carteira
    /// nao debita duas vezes, mesmo que o processo caia entre a reserva e a gravacao do bilhete.
    /// </summary>
    public static Guid IdPara(Guid clientId, string requestId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{clientId:N}:{requestId}"));
        return new Guid(hash.AsSpan(0, 16));
    }
}

/// <summary>Uma selecao do bilhete, com a odd que valeu no aceite.</summary>
public sealed class BilheteSelecao
{
    private BilheteSelecao() { } // EF

    public BilheteSelecao(string fixtureId, string marketId, string selectionId, decimal odd, long versaoVista)
    {
        FixtureId = fixtureId;
        MarketId = marketId;
        SelectionId = selectionId;
        Odd = odd;
        VersaoVista = versaoVista;
    }

    public long Id { get; private set; }
    public Guid BilheteId { get; private set; }
    public string FixtureId { get; private set; } = default!;
    public string MarketId { get; private set; } = default!;
    public string SelectionId { get; private set; } = default!;
    public decimal Odd { get; private set; }
    public long VersaoVista { get; private set; }
}
