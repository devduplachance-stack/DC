using DuplaChance.Seguranca;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DuplaChance.Carteira;

public enum MotivoRecusaBloqueio
{
    /// <summary>Bloqueio sem motivo.</summary>
    MotivoObrigatorio,
    /// <summary>A transicao nao vale no estado atual (ex.: bloquear conta ja bloqueada).</summary>
    TransicaoInvalida,
}

/// <summary>Resultado de bloquear/desbloquear: o estado da conta depois, ou a recusa com mensagem clara.</summary>
public sealed record ResultadoBloqueio(EstadoConta Estado, MotivoRecusaBloqueio? Recusa, string? Mensagem)
{
    public bool Sucesso => Recusa is null;
}

/// <summary>Estado da conta para as telas, com o ultimo bloqueio quando a conta esta Bloqueada.</summary>
public sealed record SituacaoConta(Guid ClientId, EstadoConta Estado, RegistroBloqueio? UltimoBloqueio)
{
    public bool PodeApostar => Estado != EstadoConta.Bloqueada;
}

/// <summary>
/// Bloqueio e desbloqueio manual pelo Gerente/Admin, sobre a maquina de estados da Conta. Os
/// instantes vem de fora; o servico nunca le o relogio.
///
/// Dois registros, com papeis distintos:
/// - RegistroBloqueio (tabela registro_bloqueio, no banco da Carteira): gravado NA MESMA transacao
///   que muda o estado da Conta, entao nunca diverge dela; e de onde sai o detalhe do bloqueio
///   atual (GET /api/carteira/{id}/conta).
/// - Evento na trilha de auditoria (porta IRegistroAuditoria, outro modulo/DbContext): a historia
///   cronologica de todas as acoes de gestao, para conferencia. Gravado depois da transacao.
/// </summary>
public sealed class BloqueioService
{
    public const int TamanhoMaximoMotivo = 500;

    private readonly CarteiraDbContext _db;
    private readonly IRegistroAuditoria _auditoria;
    private readonly ILogger _log;

    public BloqueioService(CarteiraDbContext db, IRegistroAuditoria auditoria, ILogger<BloqueioService>? log = null)
    {
        _db = db;
        _auditoria = auditoria;
        _log = log ?? NullLogger<BloqueioService>.Instance;
    }

    /// <summary>Ativa ou Pendente -> Bloqueada. Conta sem registro conta como Ativa (e passa a existir).</summary>
    public ResultadoBloqueio Bloquear(Guid clientId, string? motivo, Ator ator, DateTimeOffset agora)
    {
        var texto = motivo?.Trim();
        var conta = _db.Contas.Find(clientId);
        var estado = conta?.Estado ?? EstadoConta.Ativa;

        if (string.IsNullOrEmpty(texto))
            return Recusar(estado, MotivoRecusaBloqueio.MotivoObrigatorio, "informe o motivo do bloqueio");
        if (texto.Length > TamanhoMaximoMotivo)
            return Recusar(estado, MotivoRecusaBloqueio.MotivoObrigatorio, $"motivo com mais de {TamanhoMaximoMotivo} caracteres");
        if (estado == EstadoConta.Bloqueada)
            return Recusar(estado, MotivoRecusaBloqueio.TransicaoInvalida, "a conta já está bloqueada");

        if (conta is null)
        {
            conta = new Conta(clientId, agora);
            _db.Contas.Add(conta);
        }
        conta.Bloquear();
        _db.Bloqueios.Add(new RegistroBloqueio(clientId, AcaoBloqueio.Bloqueio, texto, ator.UsuarioId, estado, agora, ator.Email));
        _db.SaveChanges();

        Auditar(AcaoAuditoria.ContaBloqueada, ator, clientId, texto, estado, agora);
        return new ResultadoBloqueio(conta.Estado, null, null);
    }

    /// <summary>Bloqueada -> Ativa. Qualquer outro estado: recusa (nao ha o que desbloquear).</summary>
    public ResultadoBloqueio Desbloquear(Guid clientId, string? motivo, Ator ator, DateTimeOffset agora)
    {
        var conta = _db.Contas.Find(clientId);
        var estado = conta?.Estado ?? EstadoConta.Ativa;
        if (conta is null || estado != EstadoConta.Bloqueada)
            return Recusar(estado, MotivoRecusaBloqueio.TransicaoInvalida, $"a conta não está bloqueada (estado atual: {estado})");

        var texto = string.IsNullOrWhiteSpace(motivo) ? null : motivo.Trim();
        if (texto is { Length: > TamanhoMaximoMotivo })
            return Recusar(estado, MotivoRecusaBloqueio.MotivoObrigatorio, $"motivo com mais de {TamanhoMaximoMotivo} caracteres");

        conta.Liberar();
        _db.Bloqueios.Add(new RegistroBloqueio(clientId, AcaoBloqueio.Desbloqueio, texto, ator.UsuarioId, estado, agora, ator.Email));
        _db.SaveChanges();

        Auditar(AcaoAuditoria.ContaDesbloqueada, ator, clientId, texto, estado, agora);
        return new ResultadoBloqueio(conta.Estado, null, null);
    }

    /// <summary>Estado atual (sem registro: Ativa) e, se Bloqueada por acao manual, o ultimo bloqueio.</summary>
    public SituacaoConta Situacao(Guid clientId)
    {
        var estado = _db.Contas.Find(clientId)?.Estado ?? EstadoConta.Ativa;
        var ultimo = estado == EstadoConta.Bloqueada
            ? _db.Bloqueios
                .Where(b => b.ClientId == clientId && b.Acao == AcaoBloqueio.Bloqueio)
                .OrderByDescending(b => b.Id) // Id cresce com a insercao: o maior e o mais recente
                .FirstOrDefault()
            : null;
        return new SituacaoConta(clientId, estado, ultimo);
    }

    /// <summary>Historico de bloqueios/desbloqueios do cliente, do mais antigo ao mais recente.</summary>
    public IReadOnlyList<RegistroBloqueio> Historico(Guid clientId)
        => _db.Bloqueios.Where(b => b.ClientId == clientId).OrderBy(b => b.Id).ToList();

    private void Auditar(AcaoAuditoria acao, Ator ator, Guid clientId, string? motivo, EstadoConta anterior, DateTimeOffset agora)
        => _auditoria.RegistrarAposAcao(new EventoAuditoria(
            acao, ator, clientId, null,
            new Dictionary<string, string?> { ["motivo"] = motivo, ["estadoAnterior"] = anterior.ToString() },
            agora), _log);

    private static ResultadoBloqueio Recusar(EstadoConta estado, MotivoRecusaBloqueio motivo, string mensagem)
        => new(estado, motivo, mensagem);
}
