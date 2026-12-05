using DuplaChance.Seguranca;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DuplaChance.Identidade;

/// <summary>Segredo novo para cadastrar no app autenticador (QR a partir da Uri).</summary>
public sealed record TotpIniciado(string Segredo, string UriOtpAuth);

public enum FalhaDoisFatores
{
    UsuarioNaoEncontrado,
    /// <summary>Iniciar com 2FA ja ativo (nao troca o segredo em uso).</summary>
    JaAtivo,
    /// <summary>Confirmar sem ter iniciado.</summary>
    NaoIniciado,
    CodigoInvalido,
    /// <summary>Excesso de tentativas: nem conferiu o codigo.</summary>
    Bloqueado,
    /// <summary>Regenerar codigos ou desativar sem ter o 2FA ativo.</summary>
    NaoAtivo,
    /// <summary>Desativar com a senha atual errada (conta no limite de tentativas).</summary>
    SenhaIncorreta,
    /// <summary>
    /// Admin tentando resetar o proprio 2FA pela ferramenta de admin (que pula senha e codigo). Para
    /// sair do 2FA, o proprio usuario usa Desativar, com senha e codigo.
    /// </summary>
    ProibidoParaAdmin,
}

/// <summary>
/// Resultado das acoes do 2FA. CodigosRecuperacao: o conjunto novo em claro, devolvido UMA vez (ao
/// confirmar e ao regenerar); no banco so ficam os hashes.
/// </summary>
public sealed record ResultadoDoisFatores(
    TotpIniciado? Iniciado, FalhaDoisFatores? Falha, string? Mensagem, IReadOnlyList<string>? CodigosRecuperacao = null)
{
    public bool Sucesso => Falha is null;
    internal static ResultadoDoisFatores Ok(TotpIniciado? iniciado = null, IReadOnlyList<string>? codigos = null)
        => new(iniciado, null, null, codigos);
    internal static ResultadoDoisFatores Falhou(FalhaDoisFatores f, string mensagem) => new(null, f, mensagem);
}

/// <summary>
/// Habilitacao do 2FA pelo proprio usuario (logado): iniciar gera um segredo pendente; confirmar
/// com um codigo valido desse segredo ativa o 2FA. Ate confirmar, o login segue sem codigo.
/// </summary>
public sealed class DoisFatoresService
{
    private readonly IdentidadeDbContext _db;
    private readonly TimeProvider _relogio;
    private readonly IRegistroAuditoria? _auditoria;
    private readonly IPasswordHasher<Usuario> _hasher;
    private readonly ILogger _log;
    private readonly ProtecaoSegredoTotp _protecao;

    /// <param name="auditoria">Trilha de auditoria (desativar e resetar). Sem ela (testes de regra), nada e auditado.</param>
    public DoisFatoresService(
        IdentidadeDbContext db, TimeProvider? relogio = null, IRegistroAuditoria? auditoria = null,
        IPasswordHasher<Usuario>? hasher = null, ILogger<DoisFatoresService>? log = null, ProtecaoSegredoTotp? protecao = null)
    {
        _protecao = protecao ?? ProtecaoSegredoTotp.EmMemoria;
        _db = db;
        _relogio = relogio ?? TimeProvider.System;
        _auditoria = auditoria;
        _hasher = hasher ?? new PasswordHasher<Usuario>();
        _log = log ?? NullLogger<DoisFatoresService>.Instance;
    }

    /// <summary>Gera (ou regera, se ainda pendente) o segredo. Com 2FA ja ativo: recusa.</summary>
    public ResultadoDoisFatores Iniciar(Guid usuarioId)
    {
        var usuario = _db.Usuarios.Find(usuarioId);
        if (usuario is null)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.UsuarioNaoEncontrado, "usuário não encontrado");
        if (usuario.TotpAtivo)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.JaAtivo, "o 2FA já está ativo");

        var segredo = CodigoTotp.NovoSegredo();
        usuario.IniciarTotp(segredo, _protecao); // grava cifrado; o claro so volta nesta resposta
        _db.SaveChanges();
        return ResultadoDoisFatores.Ok(new TotpIniciado(segredo, CodigoTotp.UriOtpAuth(usuario.Login, segredo)));
    }

    /// <summary>
    /// Confere o codigo (TOTP) do segredo pendente, ativa o 2FA e gera os codigos de recuperacao,
    /// devolvidos em claro so nesta resposta. Conta no limite de tentativas.
    /// </summary>
    public ResultadoDoisFatores Confirmar(Guid usuarioId, string? codigo)
    {
        var usuario = _db.Usuarios.Find(usuarioId);
        if (usuario is null)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.UsuarioNaoEncontrado, "usuário não encontrado");
        if (usuario.TotpAtivo)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.JaAtivo, "o 2FA já está ativo");
        if (usuario.TotpSegredo is null)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.NaoIniciado, "inicie o 2FA antes de confirmar");

        var agora = _relogio.GetUtcNow();
        if (Conferir(usuario, codigo, agora) is { } falha)
            return falha;

        usuario.AtivarTotp();
        var codigos = SegundoFator.NovoConjuntoRecuperacao(_db, usuario, agora);
        _db.SaveChanges();
        return ResultadoDoisFatores.Ok(codigos: codigos);
    }

    /// <summary>
    /// Regenera os codigos de recuperacao (exige um TOTP atual valido, nao um codigo de recuperacao):
    /// os antigos deixam de valer e os novos vao em claro so nesta resposta. Conta no limite de tentativas.
    /// </summary>
    public ResultadoDoisFatores RegenerarCodigosRecuperacao(Guid usuarioId, string? codigoTotp)
    {
        var usuario = _db.Usuarios.Find(usuarioId);
        if (usuario is null)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.UsuarioNaoEncontrado, "usuário não encontrado");
        if (!usuario.TotpAtivo)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.NaoAtivo, "ative o 2FA antes de gerar códigos de recuperação");

        var agora = _relogio.GetUtcNow();
        if (Conferir(usuario, codigoTotp, agora) is { } falha)
            return falha;

        var codigos = SegundoFator.NovoConjuntoRecuperacao(_db, usuario, agora);
        _db.SaveChanges();
        return ResultadoDoisFatores.Ok(codigos: codigos);
    }

    /// <summary>
    /// O proprio usuario desliga o 2FA: exige a senha atual E um codigo valido (TOTP ou de
    /// recuperacao). Senha ou codigo errados contam no limite de tentativas; bloqueado, recusa sem
    /// conferir. Desligado: apaga o segredo e os codigos de recuperacao, e audita. Vale para qualquer
    /// perfil: o 2FA e opcional.
    /// </summary>
    public ResultadoDoisFatores Desativar(Guid usuarioId, string? senha, string? codigo, Ator ator)
    {
        var usuario = _db.Usuarios.Find(usuarioId);
        if (usuario is null)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.UsuarioNaoEncontrado, "usuário não encontrado");
        if (!usuario.TotpAtivo)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.NaoAtivo, "o 2FA não está ativo");

        var agora = _relogio.GetUtcNow();
        if (usuario.SegundoFatorBloqueado(agora))
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.Bloqueado, SegundoFator.MensagemBloqueio(usuario, agora));

        if (string.IsNullOrEmpty(senha)
            || _hasher.VerifyHashedPassword(usuario, usuario.SenhaHash, senha) == PasswordVerificationResult.Failed)
        {
            usuario.RegistrarFalhaSegundoFator(agora, SegundoFator.MaximoFalhas, SegundoFator.Cooldown);
            _db.SaveChanges();
            return usuario.SegundoFatorBloqueado(agora)
                ? ResultadoDoisFatores.Falhou(FalhaDoisFatores.Bloqueado, SegundoFator.MensagemBloqueio(usuario, agora))
                : ResultadoDoisFatores.Falhou(FalhaDoisFatores.SenhaIncorreta, "senha incorreta");
        }

        var r = SegundoFator.Verificar(_db, usuario, codigo, agora, aceitarRecuperacao: true, _protecao);
        if (r != ResultadoSegundoFator.Aceito)
            return r == ResultadoSegundoFator.Bloqueado || usuario.SegundoFatorBloqueado(agora)
                ? ResultadoDoisFatores.Falhou(FalhaDoisFatores.Bloqueado, SegundoFator.MensagemBloqueio(usuario, agora))
                : ResultadoDoisFatores.Falhou(FalhaDoisFatores.CodigoInvalido, "código inválido ou expirado");

        Desligar(usuario);
        _db.SaveChanges();
        Auditar(usuario, ator, "proprio usuario", agora);
        return ResultadoDoisFatores.Ok();
    }

    /// <summary>
    /// Admin desliga o 2FA de outro usuario (perdeu o celular e os codigos): apaga segredo e codigos;
    /// o usuario fica sem 2FA ate reativar. Audita. O proprio admin nao se reseta por aqui (o reset
    /// pula senha e codigo); para sair do proprio 2FA, usa Desativar.
    /// </summary>
    public ResultadoDoisFatores Resetar(Guid usuarioId, Ator admin)
    {
        if (usuarioId == admin.UsuarioId)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.ProibidoParaAdmin,
                "um admin não reseta o próprio 2FA: para desligar, use Desativar em /seguranca (com senha e código)");
        var usuario = _db.Usuarios.Find(usuarioId);
        if (usuario is null)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.UsuarioNaoEncontrado, "usuário não encontrado");
        if (!usuario.TotpAtivo && usuario.TotpSegredo is null)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.NaoAtivo, "o usuário não tem 2FA");

        Desligar(usuario);
        _db.SaveChanges();
        Auditar(usuario, admin, "reset pelo admin", _relogio.GetUtcNow());
        return ResultadoDoisFatores.Ok();
    }

    /// <summary>Admin destrava o 2FA de um usuario em cooldown: zera o contador e o "bloqueado ate". Devolve se estava bloqueado.</summary>
    public bool? Destravar(Guid usuarioId)
    {
        var usuario = _db.Usuarios.Find(usuarioId);
        if (usuario is null)
            return null;
        var estavaBloqueado = usuario.SegundoFatorBloqueado(_relogio.GetUtcNow());
        usuario.ZerarFalhasSegundoFator();
        _db.SaveChanges();
        return estavaBloqueado;
    }

    private void Desligar(Usuario usuario)
    {
        usuario.DesativarTotp();
        _db.CodigosRecuperacao.RemoveRange(_db.CodigosRecuperacao.Where(c => c.UsuarioId == usuario.Id));
    }

    private void Auditar(Usuario alvo, Ator ator, string modo, DateTimeOffset em)
    {
        // Alvo cliente: o evento leva o clientId, para o filtro por cliente da auditoria achar.
        var clientId = _db.PerfisCliente.Where(p => p.UsuarioId == alvo.Id).Select(p => (Guid?)p.ClientId).SingleOrDefault();
        _auditoria?.RegistrarAposAcao(new EventoAuditoria(
            AcaoAuditoria.DoisFatoresDesativado, ator, clientId, null,
            new Dictionary<string, string?>
            {
                ["modo"] = modo,
                ["usuarioAlvo"] = alvo.Id.ToString(),
                ["loginAlvo"] = alvo.Login,
                ["perfilAlvo"] = alvo.Perfil.ToString(),
            },
            em), _log);
    }

    /// <summary>Confere o TOTP com o limite de tentativas. Aceito: null; senao, a falha pronta.</summary>
    private ResultadoDoisFatores? Conferir(Usuario usuario, string? codigo, DateTimeOffset agora)
    {
        var r = SegundoFator.Verificar(_db, usuario, codigo, agora, aceitarRecuperacao: false, _protecao);
        if (r == ResultadoSegundoFator.Aceito)
            return null;
        return r == ResultadoSegundoFator.Bloqueado || usuario.SegundoFatorBloqueado(agora)
            ? ResultadoDoisFatores.Falhou(FalhaDoisFatores.Bloqueado, SegundoFator.MensagemBloqueio(usuario, agora))
            : ResultadoDoisFatores.Falhou(FalhaDoisFatores.CodigoInvalido, "código inválido ou expirado");
    }

    /// <summary>2FA ativo do usuario (pendente de confirmacao conta como inativo). Usuario inexistente: null.</summary>
    public bool? Ativo(Guid usuarioId) => _db.Usuarios.Find(usuarioId)?.TotpAtivo;

    /// <summary>SO DEV: o codigo atual de um usuario com segredo (para testar o login sem app). Sem segredo: null.</summary>
    public (string Codigo, DateTimeOffset ValidoAte)? CodigoAtualDev(string login)
    {
        var normalizado = Usuario.NormalizarLogin(login);
        var usuario = _db.Usuarios.SingleOrDefault(u => u.Login == normalizado);
        if (_protecao.Revelar(usuario?.TotpSegredo) is not { } segredo)
            return null;

        var agora = _relogio.GetUtcNow();
        var fimDoPasso = DateTimeOffset.FromUnixTimeSeconds(
            (agora.ToUnixTimeSeconds() / CodigoTotp.PassoSegundos + 1) * CodigoTotp.PassoSegundos);
        return (CodigoTotp.Gerar(segredo, agora), fimDoPasso);
    }
}
