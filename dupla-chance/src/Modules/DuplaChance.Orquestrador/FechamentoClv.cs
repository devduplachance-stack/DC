using DuplaChance.Shared.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Orquestrador;

/// <summary>
/// Linha de fechamento do CLV persistida (tabela fechamento_clv): prob. justa do ultimo preco pre-jogo da selecao,
/// gravada UMA vez quando o jogo comeca e nunca sobrescrita. A liquidacao le daqui (fallback: PriceBook em memoria),
/// entao um reinicio entre o inicio e o fim do jogo nao zera o CLV.
/// </summary>
public sealed class FechamentoClv
{
    private FechamentoClv() { } // EF

    public FechamentoClv(FechamentoSelecao f, DateTimeOffset capturadoEm)
    {
        SelectionId = f.Selecao.Value;
        MarketId = f.Mercado.Value;
        FixtureId = f.Jogo.Value;
        ProbJusta = Math.Round(f.ProbJusta, 6);
        InicioJogo = f.InicioJogo.ToUniversalTime();
        CapturadoEm = capturadoEm.ToUniversalTime();
    }

    public string SelectionId { get; private set; } = "";
    public string MarketId { get; private set; } = "";
    public string FixtureId { get; private set; } = "";
    public decimal ProbJusta { get; private set; }
    public DateTimeOffset InicioJogo { get; private set; }
    public DateTimeOffset CapturadoEm { get; private set; }
}

/// <summary>
/// Captura duravel do fechamento: a cada Liquidacao:CapturaFechamentoIntervaloSegundos le da ICapturaFechamentoPort
/// (PriceBook) as linhas dos jogos que ja comecaram e grava no banco as que ainda nao estao la. Idempotente: insere
/// so selecao ausente (nunca atualiza), e jogo ja conferido nao e reconsultado no processo. Roda tambem no desligamento
/// (deploy/reinicio), para o jogo que acabou de comecar nao perder a linha. Sem a porta, nao faz nada.
/// </summary>
public sealed class CapturaFechamentoClv : BackgroundService
{
    private readonly IServiceScopeFactory _escopos;
    private readonly TimeProvider _relogio;
    private readonly ILogger<CapturaFechamentoClv> _log;
    private readonly LiquidacaoOpcoes _opcoes;
    private readonly HashSet<string> _jogosCapturados = new(StringComparer.Ordinal);
    private readonly object _trava = new();

    public CapturaFechamentoClv(
        IServiceScopeFactory escopos, TimeProvider relogio, ILogger<CapturaFechamentoClv> log, IOptions<LiquidacaoOpcoes>? opcoes = null)
    {
        _escopos = escopos;
        _relogio = relogio;
        _log = log;
        _opcoes = opcoes?.Value ?? new LiquidacaoOpcoes();
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, _opcoes.CapturaFechamentoIntervaloSegundos)), _relogio);
        try
        {
            do
                Passo();
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        Passo(); // ultimo passo no desligamento
    }

    /// <summary>Um passo (publico para teste). Devolve quantas linhas de fechamento foram gravadas.</summary>
    public int Passo()
    {
        lock (_trava)
        {
            try
            {
                using var escopo = _escopos.CreateScope();
                var sp = escopo.ServiceProvider;
                if (sp.GetService<ICapturaFechamentoPort>() is not { } porta) return 0;
                var agora = _relogio.GetUtcNow();

                var porJogo = porta.FechamentosDeJogosIniciados(agora)
                    .Where(f => !_jogosCapturados.Contains(f.Jogo.Value))
                    .GroupBy(f => f.Jogo.Value)
                    .ToList();
                if (porJogo.Count == 0) return 0;

                var db = sp.GetRequiredService<OrquestradorDbContext>();
                var jogos = porJogo.Select(g => g.Key).ToList();
                var existentes = db.FechamentosClv.Where(f => jogos.Contains(f.FixtureId)).Select(f => f.SelectionId)
                    .ToHashSet(StringComparer.Ordinal);
                var novas = porJogo.SelectMany(g => g).Where(f => existentes.Add(f.Selecao.Value))
                    .Select(f => new FechamentoClv(f, agora)).ToList();
                if (novas.Count > 0)
                {
                    db.FechamentosClv.AddRange(novas);
                    db.SaveChanges();
                    _log.LogInformation("CLV: {Linhas} linhas de fechamento gravadas ({Jogos} jogos)", novas.Count, jogos.Count);
                }
                _jogosCapturados.UnionWith(jogos);
                return novas.Count;
            }
            catch (Exception e)
            {
                // Falha de banco: tenta de novo no proximo passo (nada marcado como capturado).
                _log.LogWarning(e, "CLV: falha ao gravar as linhas de fechamento; nova tentativa no proximo passo");
                return 0;
            }
        }
    }
}
