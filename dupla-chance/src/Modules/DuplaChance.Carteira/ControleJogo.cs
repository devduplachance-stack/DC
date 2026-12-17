namespace DuplaChance.Carteira;

/// <summary>
/// Jogo responsavel, por cliente (autosservico): autoexclusao por periodo e limites por aposta e de perda.
/// Regras (protegem o cliente de decisao por impulso):
/// - autoexclusao nao se revoga nem encurta: um pedido novo so ESTENDE;
/// - apertar um limite (menor, ou criar onde nao havia) vale NA HORA;
/// - afrouxar (maior, ou remover) so vale depois da espera (JogoResponsavel:EsperaAfrouxarHoras); ate la segue o
///   limite atual e o novo fica pendente. Pendente: PendenteVigoraEm preenchido; nos valores pendentes, null = sem
///   mudanca naquela dimensao e 0 = remover o limite.
/// </summary>
public sealed class ControleJogo
{
    public static readonly int[] PeriodosAutoexclusaoDias = [1, 7, 30];
    public static readonly int[] PeriodosPerdaDias = [1, 7, 30];
    public const int PeriodoPerdaPadraoDias = 7;

    private ControleJogo() { } // EF

    public ControleJogo(Guid clientId) => ClientId = clientId;

    public Guid ClientId { get; private set; }
    public DateTimeOffset? AutoexcluidoAte { get; private set; }
    public decimal? LimitePorAposta { get; private set; }
    public decimal? LimitePerda { get; private set; }
    public int PeriodoPerdaDias { get; private set; } = PeriodoPerdaPadraoDias;

    public decimal? PendentePorAposta { get; private set; }
    public decimal? PendentePerda { get; private set; }
    public int? PendentePeriodoPerdaDias { get; private set; }
    public DateTimeOffset? PendenteVigoraEm { get; private set; }

    public DateTimeOffset? AtualizadoEm { get; private set; }

    /// <summary>Autoexclui por N dias a partir de agora; so estende (nunca encurta uma autoexclusao em curso).</summary>
    public void Autoexcluir(int dias, DateTimeOffset agora)
    {
        if (!PeriodosAutoexclusaoDias.Contains(dias))
            throw new ArgumentException("período de autoexclusão inválido (use 1, 7 ou 30 dias)");
        var ate = agora.AddDays(dias);
        if (AutoexcluidoAte is not { } atual || ate > atual)
            AutoexcluidoAte = ate;
        AtualizadoEm = agora;
    }

    /// <summary>
    /// Define os limites (null = sem limite). Aperto vale na hora; afrouxamento fica pendente ate agora + espera.
    /// Um pedido novo substitui o pendente anterior.
    /// </summary>
    public void DefinirLimites(decimal? porAposta, decimal? perda, int periodoPerdaDias, DateTimeOffset agora, TimeSpan espera)
    {
        if (porAposta is <= 0 || perda is <= 0)
            throw new ArgumentException("limite deve ser maior que zero (deixe vazio para não ter limite)");
        if (!PeriodosPerdaDias.Contains(periodoPerdaDias))
            throw new ArgumentException("período do limite de perda inválido (use 1, 7 ou 30 dias)");

        Efetivar(agora);
        LimparPendente();

        // Por aposta.
        if (porAposta != LimitePorAposta)
        {
            if (porAposta is { } novo && (LimitePorAposta is null || novo < LimitePorAposta)) LimitePorAposta = novo;
            else PendentePorAposta = porAposta ?? 0m;
        }

        // Perda + periodo (uma dimensao): mais estrito = valor menor ou igual numa janela maior ou igual.
        if (perda != LimitePerda || (perda is not null && periodoPerdaDias != PeriodoPerdaDias))
        {
            var maisEstrito = perda is { } p && (LimitePerda is null || (p <= LimitePerda && periodoPerdaDias >= PeriodoPerdaDias));
            if (maisEstrito)
            {
                LimitePerda = perda;
                PeriodoPerdaDias = periodoPerdaDias;
            }
            else
            {
                PendentePerda = perda ?? 0m;
                PendentePeriodoPerdaDias = periodoPerdaDias;
            }
        }

        if (PendentePorAposta is not null || PendentePerda is not null)
            PendenteVigoraEm = agora + espera;
        AtualizadoEm = agora;
    }

    /// <summary>Aplica o pendente cujo prazo ja passou (muta; chame antes de gravar).</summary>
    public void Efetivar(DateTimeOffset agora)
    {
        if (PendenteVigoraEm is not { } vigora || vigora > agora) return;
        (LimitePorAposta, LimitePerda, PeriodoPerdaDias) = Efetivos(agora);
        LimparPendente();
    }

    /// <summary>Os limites que valem em 'agora' (com o pendente vencido aplicado), sem mutar.</summary>
    public (decimal? PorAposta, decimal? Perda, int PeriodoDias) Efetivos(DateTimeOffset agora)
    {
        if (PendenteVigoraEm is not { } vigora || vigora > agora)
            return (LimitePorAposta, LimitePerda, PeriodoPerdaDias);
        var porAposta = PendentePorAposta is { } pa ? (pa == 0 ? null : pa) : LimitePorAposta;
        var (perda, periodo) = PendentePerda is { } pp ? (pp == 0 ? null : pp, PendentePeriodoPerdaDias ?? PeriodoPerdaDias) : ((decimal?)LimitePerda, PeriodoPerdaDias);
        return (porAposta, perda, periodo);
    }

    public bool Autoexcluido(DateTimeOffset agora) => AutoexcluidoAte is { } ate && ate > agora;

    private void LimparPendente()
    {
        PendentePorAposta = null;
        PendentePerda = null;
        PendentePeriodoPerdaDias = null;
        PendenteVigoraEm = null;
    }
}
