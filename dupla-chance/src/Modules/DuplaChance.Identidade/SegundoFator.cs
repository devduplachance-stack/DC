using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Identidade;

public enum ResultadoSegundoFator
{
    Aceito,
    /// <summary>Codigo errado, expirado ou ja usado (contou como falha).</summary>
    Invalido,
    /// <summary>Dentro do cooldown: nem conferiu o codigo.</summary>
    Bloqueado,
}

/// <summary>
/// Verificacao do segundo fator com limite de tentativas. Cobre o TOTP e o codigo de recuperacao
/// juntos (as falhas de um e de outro somam no mesmo contador), para nao haver forca-bruta de
/// nenhum dos dois. O "agora" vem de fora.
/// </summary>
public static class SegundoFator
{
    public const int MaximoFalhas = 5;
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Confere o codigo (TOTP e, se permitido, codigo de recuperacao) e grava o resultado: sucesso
    /// zera o contador; falha incrementa e, na N-esima, bloqueia ate agora + Cooldown. Bloqueado:
    /// recusa sem conferir nem contar.
    /// </summary>
    public static ResultadoSegundoFator Verificar(
        IdentidadeDbContext db, Usuario usuario, string? codigo, DateTimeOffset agora, bool aceitarRecuperacao,
        ProtecaoSegredoTotp protecao)
    {
        if (usuario.SegundoFatorBloqueado(agora))
            return ResultadoSegundoFator.Bloqueado;

        var aceito = usuario.UsarCodigoTotp(codigo, agora, protecao)
                     || (aceitarRecuperacao && UsarCodigoRecuperacao(db, usuario, codigo, agora));
        if (aceito)
            usuario.ZerarFalhasSegundoFator();
        else
            usuario.RegistrarFalhaSegundoFator(agora, MaximoFalhas, Cooldown);

        db.SaveChanges();
        return aceito ? ResultadoSegundoFator.Aceito : ResultadoSegundoFator.Invalido;
    }

    /// <summary>"muitas tentativas de código: tente novamente em N min" (arredonda o que falta para cima).</summary>
    public static string MensagemBloqueio(Usuario usuario, DateTimeOffset agora)
    {
        var falta = (usuario.TotpBloqueadoAte ?? agora) - agora;
        var minutos = Math.Max(1, (int)Math.Ceiling(falta.TotalMinutes));
        return $"muitas tentativas de código: tente novamente em {minutos} min";
    }

    /// <summary>
    /// Troca o conjunto de codigos de recuperacao: apaga os antigos (usados ou nao) e grava os hashes
    /// dos novos. Devolve os novos em claro, para mostrar UMA vez. Nao salva: quem chama salva.
    /// </summary>
    public static IReadOnlyList<string> NovoConjuntoRecuperacao(IdentidadeDbContext db, Usuario usuario, DateTimeOffset agora)
    {
        db.CodigosRecuperacao.RemoveRange(db.CodigosRecuperacao.Where(c => c.UsuarioId == usuario.Id));
        var (emClaro, entidades) = CodigoRecuperacao.GerarConjunto(usuario.Id, agora);
        db.CodigosRecuperacao.AddRange(entidades);
        return emClaro;
    }

    private static bool UsarCodigoRecuperacao(IdentidadeDbContext db, Usuario usuario, string? codigo, DateTimeOffset agora)
    {
        if (CodigoRecuperacao.Normalizar(codigo) is not { } normalizado)
            return false;
        var hash = CodigoRecuperacao.CalcularHash(normalizado);
        var disponivel = db.CodigosRecuperacao
            .Where(c => c.UsuarioId == usuario.Id && c.UsadoEm == null)
            .AsEnumerable()
            .FirstOrDefault(c => c.Confere(hash));
        if (disponivel is null)
            return false;
        disponivel.MarcarUsado(agora);
        return true;
    }
}
