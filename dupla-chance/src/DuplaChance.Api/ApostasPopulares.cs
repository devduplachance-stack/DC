using DuplaChance.Ingestao;
using DuplaChance.Ingestao.Vitrine;
using DuplaChance.Orquestrador;
using DuplaChance.Shared.Domain;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DuplaChance.Api;

/// <summary>Trilho "Apostas populares" da home (secao "ApostasPopulares"). Tudo opcional, com padrao.</summary>
public sealed class OpcoesApostasPopulares
{
    public const string Secao = "ApostasPopulares";

    /// <summary>Janela de apostas recentes que conta como volume.</summary>
    public int JanelaHoras { get; set; } = 24;

    /// <summary>Minimo de bilhetes distintos com a selecao para ela entrar como popular.</summary>
    public int MinimoApostas { get; set; } = 2;

    /// <summary>Quantos cartoes o trilho mostra.</summary>
    public int Maximo { get; set; } = 8;

    /// <summary>De quanto em quanto tempo o retrato e recalculado (a rota so le da memoria).</summary>
    public int IntervaloSegundos { get; set; } = 120;

    /// <summary>
    /// Teto, em R$, da exposicao aberta da casa numa selecao (liability se ela vencer, ver ExposicaoAberta). Acima dele,
    /// a selecao nao entra no trilho (nem pelo volume, nem pelo fallback): a casa nao destaca onde ja esta exposta.
    /// Padrao 2500 = metade do Risco:ExposicaoMaximaPorResultado padrao (5000).
    /// </summary>
    public decimal TetoExposicaoSelecao { get; set; } = 2500m;
}

/// <summary>
/// Um cartao do trilho: uma selecao, no preco de agora. Origem "volume" (Apostas = bilhetes recentes com ela) ou
/// "destaque" (fallback: mercado principal de um jogo em destaque; Apostas null).
/// </summary>
public sealed record ApostaPopularResposta(
    string Jogo, string Mercado, string Selecao, string Rotulo, string NomeMercado, string DescricaoJogo,
    string? Competicao, DateTimeOffset? Inicio, decimal Odd, long Versao, int? Apostas, string Origem);

/// <summary>
/// Apostas populares: as selecoes mais apostadas na janela recente (bilhetes distintos, depois stake), uma por jogo,
/// so pre-jogo com preco aberto e com a exposicao aberta da casa ate OpcoesApostasPopulares.TetoExposicaoSelecao. Pouco volume: completa com o favorito do 1x2 dos jogos em destaque da vitrine, entao
/// o trilho nunca fica vazio enquanto houver jogo com odd.
/// <para><b>Cache</b>: o banco e consultado so no recalculo periodico (<see cref="AtualizacaoApostasPopulares"/>); a
/// rota le o retrato da memoria e so junta o preco atual do book (memoria), para a odd e a versao baterem no aceite.
/// Sem retrato ainda (request antes do 1o ciclo), calcula uma vez, sob trava.</para>
/// </summary>
public sealed class ApostasPopulares
{
    public const string OrigemVolume = "volume";
    public const string OrigemDestaque = "destaque";

    /// <summary>Candidato do retrato, na ordem de prioridade (populares primeiro, depois o fallback).</summary>
    public sealed record Candidato(SelectionId Selecao, FixtureId Jogo, int? Apostas, string Origem);

    private sealed record Retrato(DateTimeOffset Calculado, IReadOnlyList<Candidato> Candidatos);

    private readonly IServiceScopeFactory _escopos;
    private readonly PriceBook _book;
    private readonly CatalogoVitrine _catalogo;
    private readonly TimeProvider _relogio;
    private readonly IOptionsMonitor<OpcoesApostasPopulares> _opcoes;
    private readonly object _trava = new();
    private volatile Retrato? _retrato;
    private long _recalculos;

    public ApostasPopulares(IServiceScopeFactory escopos, PriceBook book, CatalogoVitrine catalogo, TimeProvider relogio,
        IOptionsMonitor<OpcoesApostasPopulares> opcoes)
    {
        _escopos = escopos;
        _book = book;
        _catalogo = catalogo;
        _relogio = relogio;
        _opcoes = opcoes;
    }

    /// <summary>Quantas vezes o retrato foi calculado (consulta ao banco). Diagnostico e testes.</summary>
    public long Recalculos => Interlocked.Read(ref _recalculos);

    /// <summary>Recalcula o retrato agora (timer e testes; nunca por request, salvo o primeiro).</summary>
    public void Recalcular()
    {
        lock (_trava)
            _retrato = Calcular(_relogio.GetUtcNow());
    }

    /// <summary>O trilho, do retrato em memoria + precos atuais do book.</summary>
    public IReadOnlyList<ApostaPopularResposta> Atuais()
    {
        var retrato = _retrato;
        if (retrato is null)
        {
            lock (_trava)
                retrato = _retrato ??= Calcular(_relogio.GetUtcNow());
        }

        var agora = _relogio.GetUtcNow();
        var maximo = Math.Clamp(_opcoes.CurrentValue.Maximo, 1, 20);
        var jogos = new HashSet<FixtureId>();
        var lista = new List<ApostaPopularResposta>();
        foreach (var c in retrato.Candidatos)
        {
            if (lista.Count >= maximo) break;
            if (jogos.Contains(c.Jogo)) continue;
            if (Montar(c, agora) is not { } item) continue;
            jogos.Add(c.Jogo);
            lista.Add(item);
        }
        return lista;
    }

    // Selecao apostavel agora (preco aberto, mercado aberto, pre-jogo): o cartao; senao null.
    private ApostaPopularResposta? Montar(Candidato c, DateTimeOffset agora)
    {
        if (_book.ObterPreco(c.Selecao) is not { Estado: PriceState.Open } preco) return null;
        if (_book.ObterVinculo(c.Selecao) is not { } v) return null;
        if (v.AoVivo || (v.InicioJogo is { } inicio && inicio <= agora) || !_book.MercadoAberto(v.MarketId)) return null;
        return new ApostaPopularResposta(
            v.FixtureId.Value, v.MarketId.Value, c.Selecao.Value, v.RotuloSelecao ?? c.Selecao.Value,
            v.NomeMercado ?? v.MarketId.Value,
            v is { Mandante: { } m, Visitante: { } vi } ? $"{m} x {vi}" : v.FixtureId.Value,
            v.Competicao, v.InicioJogo, preco.Odd, preco.Version, c.Apostas, c.Origem);
    }

    private Retrato Calcular(DateTimeOffset agora)
    {
        Interlocked.Increment(ref _recalculos);
        var opcoes = _opcoes.CurrentValue;
        using var escopo = _escopos.CreateScope();
        var db = escopo.ServiceProvider.GetRequiredService<OrquestradorDbContext>();
        // Exposicao no mesmo recalculo periodico (nunca por request): selecao acima do teto fica de fora.
        var exposicao = ExposicaoAberta.PorSelecao(db);
        bool DentroDoTeto(SelectionId s) => exposicao.GetValueOrDefault(s.Value) <= opcoes.TetoExposicaoSelecao;

        var candidatos = new List<Candidato>();
        candidatos.AddRange(PorVolume(db, agora, opcoes).Where(c => DentroDoTeto(c.Selecao)));
        candidatos.AddRange(DoDestaque(DentroDoTeto));
        return new Retrato(agora, candidatos);
    }

    private static List<Candidato> PorVolume(OrquestradorDbContext db, DateTimeOffset agora, OpcoesApostasPopulares opcoes)
    {
        var desde = agora.ToUniversalTime().AddHours(-Math.Max(1, opcoes.JanelaHoras));
        var pernas = db.Bilhetes.AsNoTracking()
            .Where(b => b.CriadoEm >= desde)
            .SelectMany(b => b.Selecoes.Select(s => new { b.Id, b.Valor, s.SelectionId, s.FixtureId }))
            .ToList();
        return pernas
            .GroupBy(p => p.SelectionId)
            .Select(g => new { Selecao = g.Key, Jogo = g.First().FixtureId, Apostas = g.Select(p => p.Id).Distinct().Count(), Volume = g.Sum(p => p.Valor) })
            .Where(x => x.Apostas >= Math.Max(1, opcoes.MinimoApostas))
            .OrderByDescending(x => x.Apostas).ThenByDescending(x => x.Volume).ThenBy(x => x.Selecao, StringComparer.Ordinal)
            .Select(x => new Candidato(new SelectionId(x.Selecao), new FixtureId(x.Jogo), x.Apostas, OrigemVolume))
            .ToList();
    }

    // Fallback: em cada jogo em destaque do futebol, o favorito do 1x2 (menor odd aberta), se dentro do teto de exposicao.
    private IEnumerable<Candidato> DoDestaque(Func<SelectionId, bool> dentroDoTeto)
    {
        foreach (var jogo in _catalogo.Destaque(Esportes.Futebol, 12))
        {
            var mercado = _book.ObterJogo(jogo)?.Mercados.FirstOrDefault(m => m.Aberto && m.Mercado.Tipo == "1x2");
            var favorito = mercado?.Selecoes
                .Where(s => s.Preco is { Estado: PriceState.Open })
                .OrderBy(s => s.Preco!.Odd).ThenBy(s => s.Selecao.Id.Value, StringComparer.Ordinal)
                .FirstOrDefault();
            // Favorito acima do teto: o jogo fica de fora (nao troca por outro resultado do 1x2).
            if (favorito is not null && dentroDoTeto(favorito.Selecao.Id))
                yield return new Candidato(favorito.Selecao.Id, jogo, null, OrigemDestaque);
        }
    }
}

/// <summary>Recalcula o trilho de tempos em tempos. Nao segura a subida e nenhum erro derruba a API.</summary>
public sealed class AtualizacaoApostasPopulares : BackgroundService
{
    private readonly ApostasPopulares _populares;
    private readonly TimeProvider _relogio;
    private readonly IOptionsMonitor<OpcoesApostasPopulares> _opcoes;
    private readonly ILogger<AtualizacaoApostasPopulares> _log;

    public AtualizacaoApostasPopulares(ApostasPopulares populares, TimeProvider relogio,
        IOptionsMonitor<OpcoesApostasPopulares> opcoes, ILogger<AtualizacaoApostasPopulares> log)
    {
        _populares = populares;
        _relogio = relogio;
        _opcoes = opcoes;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    _populares.Recalcular();
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    _log.LogError("Apostas populares: falha ao recalcular ({Tipo}): {Erro}", e.GetType().Name, e.Message);
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(10, _opcoes.CurrentValue.IntervaloSegundos)), _relogio, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // desligando
        }
    }
}

public static class ApostasPopularesRegistro
{
    public static IServiceCollection AddApostasPopulares(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<OpcoesApostasPopulares>(config.GetSection(OpcoesApostasPopulares.Secao));
        services.AddSingleton<ApostasPopulares>();
        services.AddHostedService<AtualizacaoApostasPopulares>();
        return services;
    }

    /// <summary>GET /api/vitrine/populares (publico): o trilho da home, servido da memoria.</summary>
    public static void MapApostasPopulares(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/vitrine/populares", Ok<List<ApostaPopularResposta>> (ApostasPopulares populares) =>
                TypedResults.Ok(populares.Atuais().ToList()))
            .CacheavelNaBorda()
            .AllowAnonymous()
            .WithTags("Vitrine");
}
