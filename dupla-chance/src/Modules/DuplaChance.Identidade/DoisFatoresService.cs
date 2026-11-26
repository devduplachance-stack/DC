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
}

public sealed record ResultadoDoisFatores(TotpIniciado? Iniciado, FalhaDoisFatores? Falha, string? Mensagem)
{
    public bool Sucesso => Falha is null;
    internal static ResultadoDoisFatores Ok(TotpIniciado? iniciado = null) => new(iniciado, null, null);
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

    public DoisFatoresService(IdentidadeDbContext db, TimeProvider? relogio = null)
    {
        _db = db;
        _relogio = relogio ?? TimeProvider.System;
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
        usuario.IniciarTotp(segredo);
        _db.SaveChanges();
        return ResultadoDoisFatores.Ok(new TotpIniciado(segredo, CodigoTotp.UriOtpAuth(usuario.Login, segredo)));
    }

    /// <summary>Confere o codigo do segredo pendente e ativa o 2FA.</summary>
    public ResultadoDoisFatores Confirmar(Guid usuarioId, string? codigo)
    {
        var usuario = _db.Usuarios.Find(usuarioId);
        if (usuario is null)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.UsuarioNaoEncontrado, "usuário não encontrado");
        if (usuario.TotpAtivo)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.JaAtivo, "o 2FA já está ativo");
        if (usuario.TotpSegredo is null)
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.NaoIniciado, "inicie o 2FA antes de confirmar");
        if (!usuario.UsarCodigoTotp(codigo, _relogio.GetUtcNow()))
            return ResultadoDoisFatores.Falhou(FalhaDoisFatores.CodigoInvalido, "código inválido ou expirado");

        usuario.AtivarTotp();
        _db.SaveChanges();
        return ResultadoDoisFatores.Ok();
    }

    /// <summary>SO DEV: o codigo atual de um usuario com segredo (para testar o login sem app). Sem segredo: null.</summary>
    public (string Codigo, DateTimeOffset ValidoAte)? CodigoAtualDev(string login)
    {
        var normalizado = Usuario.NormalizarLogin(login);
        var usuario = _db.Usuarios.SingleOrDefault(u => u.Login == normalizado);
        if (usuario?.TotpSegredo is not { } segredo)
            return null;

        var agora = _relogio.GetUtcNow();
        var fimDoPasso = DateTimeOffset.FromUnixTimeSeconds(
            (agora.ToUnixTimeSeconds() / CodigoTotp.PassoSegundos + 1) * CodigoTotp.PassoSegundos);
        return (CodigoTotp.Gerar(segredo, agora), fimDoPasso);
    }
}
