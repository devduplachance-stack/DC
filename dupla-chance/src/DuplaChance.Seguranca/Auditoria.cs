using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Logging;

namespace DuplaChance.Seguranca;

/// <summary>Acoes de gestao auditadas. Gravado como inteiro: nunca renumerar.</summary>
public enum AcaoAuditoria
{
    CreditoLiberado = 1,
    BilheteLiquidado = 2,
    ContaBloqueada = 3,
    ContaDesbloqueada = 4,
    /// <summary>Fechamento semanal de um cliente (automatico: ator Sistema).</summary>
    FechamentoSemana = 5,
    /// <summary>Gerente/Admin registrou o pagamento (Pix) da pendencia: conta Pendente -> Ativa.</summary>
    PendenciaQuitada = 6,
    /// <summary>2FA desligado: pelo proprio usuario (senha + codigo) ou resetado por um Admin.</summary>
    DoisFatoresDesativado = 7,
    /// <summary>Admin alterou o fator global das odds. Sem cliente; detalhes "anterior" e "novo" (em %).</summary>
    FatorOddsAlterado = 8,
    LiquidacaoPendenteManual = 9,
    /// <summary>O cliente encerrou a aposta aberta antes da liquidacao (cashout). Ator = o proprio cliente.</summary>
    Cashout = 10,
    /// <summary>Admin criou uma conta de Gerente. Sem cliente; detalhe "email".</summary>
    GerenteCriado = 11,
    /// <summary>Relatorio semanal enviado por e-mail (ator Sistema). Sem cliente; detalhes "inicio", "fim", "destinatarios" (quantidade).</summary>
    RelatorioSemanalEnviado = 12,
}

/// <summary>
/// Quem fez a acao: o usuario do token, o perfil e o e-mail dele naquele momento. Email e opcional
/// (token sem a claim): as telas caem de volta para o UsuarioId.
/// </summary>
public sealed record Ator(Guid UsuarioId, string Perfil, string? Email = null)
{
    /// <summary>Tamanho maximo do e-mail gravado (o mesmo do Login da Identidade).</summary>
    public const int TamanhoMaximoEmail = 254;

    /// <summary>
    /// Ator das acoes que nenhum usuario disparou (fechamento semanal, bloqueio por pendencia
    /// vencida). Id e e-mail fixos; nao existe usuario nem token com esse perfil.
    /// </summary>
    public static readonly Ator Sistema = new(
        Guid.Parse("5157e3a0-0000-4000-8000-000000000001"), Perfis.Sistema, "sistema@duplachance");

    public bool EhSistema => Perfil == Perfis.Sistema;
}

/// <summary>
/// Um evento da trilha de auditoria. Alvo: o cliente afetado e, quando houver, o bilhete.
/// Detalhes: pares chave/valor ja formatados como texto invariante (ex.: "valor" = "100.00").
/// </summary>
public sealed record EventoAuditoria(
    AcaoAuditoria Acao,
    Ator Ator,
    Guid? ClienteId,
    Guid? BilheteId,
    IReadOnlyDictionary<string, string?> Detalhes,
    DateTimeOffset Em);

/// <summary>
/// Porta de escrita da auditoria. Implementada pelo modulo Auditoria; Carteira e Orquestrador
/// dependem so desta interface, nunca do modulo.
/// </summary>
public interface IRegistroAuditoria
{
    /// <summary>Acrescenta o evento a trilha (so insercao).</summary>
    void Registrar(EventoAuditoria evento);
}

public static class AtorDoToken
{
    /// <summary>
    /// Ator a partir do token (sub + perfil, e o e-mail da claim "email" quando houver). Sem sub ou
    /// perfil: null. Sem e-mail (ou em branco): Email null, o Ator continua valido.
    /// </summary>
    public static Ator? Ator(this ClaimsPrincipal usuario)
        => usuario.UsuarioIdDoToken() is { } id && usuario.FindFirst(ClaimsDuplaChance.Perfil)?.Value is { Length: > 0 } perfil
            ? new Ator(id, perfil, EmailDoToken(usuario))
            : null;

    private static string? EmailDoToken(ClaimsPrincipal usuario)
        => usuario.FindFirst(ClaimsDuplaChance.Email)?.Value?.Trim() is { Length: > 0 and <= Seguranca.Ator.TamanhoMaximoEmail } email
            ? email
            : null;
}

/// <summary>Formatacao dos valores dos detalhes: sempre invariante, para a trilha nao depender de cultura.</summary>
public static class DetalheAuditoria
{
    public static string Dinheiro(decimal valor) => valor.ToString("0.00", CultureInfo.InvariantCulture);
}

public static class RegistroAuditoriaExtensions
{
    /// <summary>
    /// Registra DEPOIS que a acao ja foi gravada no banco do modulo. A auditoria vive em outro
    /// DbContext, entao nao entra na mesma transacao: se a gravacao do evento falhar, a acao nao e
    /// desfeita nem a requisicao falha; o evento inteiro vai para o log da aplicacao como Critical,
    /// para ser reposto a mao. (Garantia forte exige outbox na transacao do modulo: proximo passo.)
    /// </summary>
    public static void RegistrarAposAcao(
        this IRegistroAuditoria auditoria, EventoAuditoria evento, ILogger log)
    {
        try
        {
            auditoria.Registrar(evento);
        }
        catch (Exception ex)
        {
            log.LogCritical(
                ex, "AUDITORIA NAO GRAVADA: {Acao} por {Usuario} {Email} ({Perfil}) cliente {Cliente} bilhete {Bilhete} em {Em} detalhes {@Detalhes}",
                evento.Acao, evento.Ator.UsuarioId, evento.Ator.Email, evento.Ator.Perfil, evento.ClienteId, evento.BilheteId, evento.Em, evento.Detalhes);
        }
    }
}
