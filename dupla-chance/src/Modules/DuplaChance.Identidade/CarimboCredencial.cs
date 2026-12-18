using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using DuplaChance.Seguranca;
using Microsoft.Extensions.DependencyInjection;

namespace DuplaChance.Identidade;

/// <summary>
/// Carimbo de seguranca (Usuario.VersaoCredencial) conferido em toda requisicao autenticada: o token leva a versao
/// do momento do login (claim "cv"); se a do usuario subiu (reset de senha), o token e recusado (401).
///
/// Sem ir ao banco por requisicao: a versao de cada usuario fica em memoria por <see cref="Validade"/> e o reset a
/// atualiza na hora (<see cref="Atualizar"/>). Instancia unica (Render, 1 replica): o cache local e a verdade; com
/// mais replicas, a outra veria o reset em ate Validade.
/// Token sem a claim (emitido antes deste carimbo existir) vale como versao 0: continua valendo ate o 1o reset.
/// </summary>
public sealed class CarimboCredencial
{
    /// <summary>Nome da claim no JWT.</summary>
    public const string Claim = "cv";

    public static readonly TimeSpan Validade = TimeSpan.FromMinutes(10);

    private readonly Func<Guid, int?> _carregar;
    private readonly TimeProvider _relogio;
    private readonly ConcurrentDictionary<Guid, (int Versao, DateTimeOffset Em)> _cache = new();

    /// <param name="carregar">Versao atual do usuario no banco; null = usuario nao existe.</param>
    public CarimboCredencial(Func<Guid, int?> carregar, TimeProvider relogio)
    {
        _carregar = carregar;
        _relogio = relogio;
    }

    /// <summary>Le do banco por um escopo proprio (o validador do JwtBearer roda fora do escopo de um servico).</summary>
    public static CarimboCredencial DoBanco(IServiceScopeFactory escopos, TimeProvider relogio) => new(id =>
    {
        using var escopo = escopos.CreateScope();
        var db = escopo.ServiceProvider.GetRequiredService<IdentidadeDbContext>();
        return db.Usuarios.Where(u => u.Id == id).Select(u => (int?)u.VersaoCredencial).SingleOrDefault();
    }, relogio);

    /// <summary>Versao atual (cache de <see cref="Validade"/>, ou do banco); null = usuario nao existe.</summary>
    public int? Atual(Guid usuario)
    {
        var agora = _relogio.GetUtcNow();
        if (_cache.TryGetValue(usuario, out var c) && agora - c.Em < Validade) return c.Versao;
        var v = _carregar(usuario);
        if (v is { } versao) _cache[usuario] = (versao, agora);
        else _cache.TryRemove(usuario, out _);
        return v;
    }

    /// <summary>Depois de gravar uma versao nova (reset): o cache passa a recusar os tokens antigos ja.</summary>
    public void Atualizar(Guid usuario, int versao) => _cache[usuario] = (versao, _relogio.GetUtcNow());

    /// <summary>O token ainda vale? sub do usuario + claim "cv" (ausente = 0) igual a versao atual.</summary>
    public bool Valido(ClaimsPrincipal principal)
    {
        if (!Guid.TryParse(principal.FindFirst(ClaimsDuplaChance.Sub)?.Value, out var usuario)) return false;
        var texto = principal.FindFirst(Claim)?.Value;
        var versaoToken = texto is null ? 0 : int.TryParse(texto, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -1;
        return Atual(usuario) is { } atual && atual == versaoToken;
    }
}
