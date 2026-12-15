using System.Globalization;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DuplaChance.BackOffice;

/// <summary>
/// Fator vigente em memoria (singleton): e o <see cref="IAjusteOddsPort"/> que a Ingestao usa a cada
/// preco, entao nao pode ir ao banco por selecao. Carrega do banco na primeira leitura (falhou: a
/// proxima tenta de novo) e e atualizado por <see cref="FatorOddsService"/> logo depois de gravar.
/// Instancia unica (Cloud Run, min=max=1): com varias instancias, cada uma so veria a mudanca feita nela mesma.
/// </summary>
public sealed class FatorOddsVigente : IAjusteOddsPort
{
    private readonly IServiceScopeFactory _escopos;
    private readonly object _trava = new();
    private decimal? _fator;

    public FatorOddsVigente(IServiceScopeFactory escopos) => _escopos = escopos;

    /// <summary>Serializa as alteracoes (o "valor anterior" da auditoria nao pode se perder numa corrida).</summary>
    internal SemaphoreSlim Escrita { get; } = new(1, 1);

    public decimal Fator
    {
        get
        {
            lock (_trava)
            {
                if (_fator is { } f)
                    return f;
            }
            var carregado = Carregar();
            lock (_trava)
                return _fator ??= carregado;
        }
    }

    public decimal Ajustar(decimal oddBase) => FatorOdds.Aplicar(oddBase, Fator);

    /// <inheritdoc />
    public event Action? Alterado;

    /// <summary>Novo fator vigente; dispara Alterado (fora da trava) so se o valor mudou.</summary>
    internal void Definir(decimal fator)
    {
        bool mudou;
        lock (_trava)
        {
            // Ainda nao carregado: ninguem viu odd ofertada com o valor antigo, nada a reemitir.
            mudou = _fator is { } antes && antes != fator;
            _fator = fator;
        }
        if (mudou)
            Alterado?.Invoke();
    }

    private decimal Carregar()
    {
        using var escopo = _escopos.CreateScope();
        var db = escopo.ServiceProvider.GetRequiredService<BackOfficeDbContext>();
        return db.ConfigOdds.AsNoTracking().Where(c => c.Id == ConfigOdds.IdUnico)
            .Select(c => (decimal?)c.FatorPercentual).FirstOrDefault() ?? FatorOdds.Padrao;
    }
}

/// <summary>Estado do fator para a tela do admin.</summary>
public sealed record FatorOddsEstado(decimal FatorPercentual, DateTimeOffset? AtualizadoEm, string? AtualizadoPor);

/// <summary>Resultado de uma alteracao: Erro preenchido = recusada (nada mudou).</summary>
public sealed record AlteracaoFatorOdds(FatorOddsEstado? Estado, string? Erro);

/// <summary>Leitura e alteracao do fator (persistido no BackOffice, auditado na Auditoria).</summary>
public sealed class FatorOddsService
{
    private readonly BackOfficeDbContext _db;
    private readonly FatorOddsVigente _vigente;
    private readonly IRegistroAuditoria _auditoria;
    private readonly TimeProvider _relogio;
    private readonly ILogger<FatorOddsService> _log;

    public FatorOddsService(
        BackOfficeDbContext db, FatorOddsVigente vigente, IRegistroAuditoria auditoria, TimeProvider relogio,
        ILogger<FatorOddsService> log)
    {
        _db = db;
        _vigente = vigente;
        _auditoria = auditoria;
        _relogio = relogio;
        _log = log;
    }

    public FatorOddsEstado Obter()
    {
        var c = _db.ConfigOdds.AsNoTracking().FirstOrDefault(x => x.Id == ConfigOdds.IdUnico);
        return c is null
            ? new FatorOddsEstado(FatorOdds.Padrao, null, null)
            : new FatorOddsEstado(c.FatorPercentual, c.AtualizadoEm, c.AtualizadoPor);
    }

    /// <summary>
    /// Grava o novo fator, passa a valer na hora (memoria) e audita anterior -> novo. Mesmo valor do
    /// vigente: nada muda e nada e auditado.
    /// </summary>
    public async Task<AlteracaoFatorOdds> AlterarAsync(decimal novo, Ator ator, CancellationToken ct = default)
    {
        if (FatorOdds.Validar(novo) is { } erro)
            return new AlteracaoFatorOdds(null, erro);

        await _vigente.Escrita.WaitAsync(ct);
        try
        {
            var config = await _db.ConfigOdds.FirstOrDefaultAsync(x => x.Id == ConfigOdds.IdUnico, ct);
            var anterior = config?.FatorPercentual ?? FatorOdds.Padrao;
            if (anterior == novo)
            {
                _vigente.Definir(anterior);
                return new AlteracaoFatorOdds(Obter(), null);
            }

            var agora = _relogio.GetUtcNow();
            if (config is null)
                _db.ConfigOdds.Add(new ConfigOdds(novo, agora, ator.Email));
            else
                config.Alterar(novo, agora, ator.Email);
            await _db.SaveChangesAsync(ct);
            _vigente.Definir(novo);

            _auditoria.RegistrarAposAcao(new EventoAuditoria(
                AcaoAuditoria.FatorOddsAlterado, ator, ClienteId: null, BilheteId: null,
                new Dictionary<string, string?>
                {
                    ["anterior"] = Percentual(anterior),
                    ["novo"] = Percentual(novo),
                },
                agora), _log);

            return new AlteracaoFatorOdds(Obter(), null);
        }
        finally
        {
            _vigente.Escrita.Release();
        }
    }

    /// <summary>Texto invariante com sinal, como os outros detalhes da trilha: "-5.00", "0.00", "10.00".</summary>
    private static string Percentual(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);
}
