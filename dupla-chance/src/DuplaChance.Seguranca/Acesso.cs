using System.Security.Claims;

namespace DuplaChance.Seguranca;

/// <summary>Nomes das claims do JWT emitido pelo modulo Identidade.</summary>
public static class ClaimsDuplaChance
{
    public const string Sub = "sub";
    public const string Email = "email";
    /// <summary>Perfil (Admin, Gerente, Cliente). E o RoleClaimType do JwtBearer: vale para [Authorize(Roles)].</summary>
    public const string Perfil = "perfil";
    /// <summary>Id da carteira; so existe no token de Cliente.</summary>
    public const string ClientId = "clientId";
}

/// <summary>Perfis como texto, para [Authorize(Roles = ...)]. Iguais aos nomes do enum Perfil da Identidade.</summary>
public static class Perfis
{
    public const string Admin = "Admin";
    public const string Gerente = "Gerente";
    public const string Cliente = "Cliente";

    /// <summary>
    /// So para a auditoria (Ator.Sistema): acoes automaticas. Nao e perfil de usuario; nenhum token
    /// o carrega, entao nao serve em [Authorize(Roles)].
    /// </summary>
    public const string Sistema = "Sistema";

    /// <summary>Gerente ou Admin (acoes de gestao).</summary>
    public const string Gestao = Gerente + "," + Admin;
}

/// <summary>Decisao sobre uma consulta que pode ser restrita a um cliente.</summary>
/// <param name="Permitido">false: responder 403.</param>
/// <param name="ClienteId">Filtro a aplicar; null = todos os clientes (so para gestao).</param>
public readonly record struct FiltroDeCliente(bool Permitido, Guid? ClienteId)
{
    public static readonly FiltroDeCliente Negado = new(false, null);
}

/// <summary>
/// Regras de acesso a dados de cliente a partir do usuario do token. O clientId de uma acao do
/// cliente vem SEMPRE da claim, nunca do corpo ou da rota.
/// </summary>
public static class AcessoCliente
{
    public static bool EhGestao(this ClaimsPrincipal usuario)
        => usuario.HasClaim(ClaimsDuplaChance.Perfil, Perfis.Gerente)
        || usuario.HasClaim(ClaimsDuplaChance.Perfil, Perfis.Admin);

    public static bool EhCliente(this ClaimsPrincipal usuario)
        => usuario.HasClaim(ClaimsDuplaChance.Perfil, Perfis.Cliente);

    /// <summary>UsuarioId da claim "sub". Ausente ou invalido: null.</summary>
    public static Guid? UsuarioIdDoToken(this ClaimsPrincipal usuario)
        => Guid.TryParse(usuario.FindFirst(ClaimsDuplaChance.Sub)?.Value, out var id) ? id : null;

    /// <summary>ClientId da claim, so para Cliente. Ausente ou invalido: null.</summary>
    public static Guid? ClientIdDoToken(this ClaimsPrincipal usuario)
        => usuario.EhCliente() && Guid.TryParse(usuario.FindFirst(ClaimsDuplaChance.ClientId)?.Value, out var id)
            ? id
            : null;

    /// <summary>Dono OU gestao: Gerente/Admin acessam qualquer cliente; Cliente so o proprio.</summary>
    public static bool PodeAcessarCliente(this ClaimsPrincipal usuario, Guid clienteId)
        => usuario.EhGestao() || usuario.ClientIdDoToken() == clienteId;

    /// <summary>
    /// Filtro de uma listagem por cliente. Gestao: usa o filtro pedido (null = todos). Cliente:
    /// sempre o proprio clientId, ignorando o pedido. Qualquer outro caso: negado.
    /// </summary>
    public static FiltroDeCliente FiltroDeCliente(this ClaimsPrincipal usuario, Guid? clienteIdPedido)
    {
        if (usuario.EhGestao())
            return new FiltroDeCliente(true, clienteIdPedido);
        return usuario.ClientIdDoToken() is { } proprio
            ? new FiltroDeCliente(true, proprio)
            : Seguranca.FiltroDeCliente.Negado;
    }
}
