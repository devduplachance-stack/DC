using System.Security.Claims;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DuplaChance.Identidade;

/// <summary>
/// Cadastro, login e perfis (Admin, Gerente, Cliente). Entidades proprias + PasswordHasher + JWT,
/// sem o ASP.NET Core Identity completo. O modulo emite o token e tambem configura o JwtBearer,
/// para emissao e validacao usarem sempre os mesmos parametros.
/// </summary>
public sealed class IdentidadeModule : IModule
{
    public string Nome => "Identidade";

    /// <summary>Codigo do corpo do 401 quando a senha esta certa mas falta (ou falhou) o 2FA: o front pede o codigo.</summary>
    public const string CodigoDoisFatoresObrigatorio = "DoisFatoresObrigatorio";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<IdentidadeDbContext>(o =>
        {
            // Dev sem Postgres: banco em memoria, perdido ao reiniciar. Nunca ligar fora de dev.
            if (config.GetValue<bool>("Banco:EmMemoria"))
                o.UseInMemoryDatabase("identidade");
            else
                o.UseNpgsql(config.GetConnectionString("Postgres"));
        });
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPasswordHasher<Usuario>, PasswordHasher<Usuario>>();
        services.AddScoped<CadastroService>();
        services.AddScoped<AutenticacaoService>();
        services.AddScoped<DoisFatoresService>();
        services.AddScoped<ClientesConsulta>();

        // Sem Jwt:Chave (ou curta demais) a API nao sobe: em producao ela vem de secret.
        services.AddOptions<OpcoesJwt>()
            .Bind(config.GetSection(OpcoesJwt.Secao))
            .Validate(o => !string.IsNullOrWhiteSpace(o.Emissor), "Jwt:Emissor nao configurado.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Audiencia), "Jwt:Audiencia nao configurada.")
            .Validate(o => System.Text.Encoding.UTF8.GetByteCount(o.Chave) >= 32,
                "Jwt:Chave ausente ou com menos de 32 bytes (em producao, configure via secret).")
            .Validate(o => o.ValidadeMinutos > 0, "Jwt:ValidadeMinutos deve ser positivo.")
            .ValidateOnStart();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<OpcoesJwt>>((bearer, jwt) =>
            {
                bearer.MapInboundClaims = false; // mantem "sub", "perfil" e "clientId" com esses nomes
                bearer.TokenValidationParameters = AutenticacaoService.ParametrosDeValidacao(jwt.Value);
            });

        services.Configure<SementesDev>(config.GetSection(SementesDev.Secao));
        services.AddHostedService<SemeadorDev>();
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        // Sem AllowAnonymous no grupo: ele venceria o RequireAuthorization de /clientes.
        var grupo = endpoints.MapGroup("/api/identidade").WithTags("Identidade");

        grupo.MapPost("/cadastro",
            Results<Created<UsuarioResposta>, BadRequest<ErroIdentidade>, Conflict<ErroIdentidade>>
            (DadosCadastroCliente dados, CadastroService cadastro, TimeProvider relogio) =>
        {
            var r = cadastro.CadastrarCliente(dados, relogio.GetUtcNow());
            if (r.Usuario is { } u)
                return TypedResults.Created(
                    $"/api/identidade/usuarios/{u.UsuarioId}",
                    new UsuarioResposta(u.UsuarioId, u.Login, u.Perfil.ToString(), u.ClientId, u.CriadoEm));

            var erro = new ErroIdentidade(r.Recusa!.Value.ToString(), r.Mensagem!);
            return r.Recusa is MotivoRecusaCadastro.LoginEmUso or MotivoRecusaCadastro.CpfEmUso
                ? TypedResults.Conflict(erro)
                : TypedResults.BadRequest(erro);
        }).AllowAnonymous();

        grupo.MapPost("/login",
            Results<Ok<TokenResposta>, UnauthorizedHttpResult, JsonHttpResult<ErroIdentidade>>
            (LoginRequest req, AutenticacaoService autenticacao) =>
        {
            var r = autenticacao.Autenticar(req.Login, req.Senha, req.Codigo);
            if (r.Token is { } t)
                return TypedResults.Ok(new TokenResposta(t.Token, "Bearer", t.ExpiraEm, t.UsuarioId, t.Perfil.ToString(), t.ClientId));

            // E-mail ou senha errados: 401 sem corpo, igual para os dois (nao revela quais e-mails
            // existem nem quem tem 2FA). So quem acertou a senha recebe o 401 do 2FA, com corpo.
            return r.Falha switch
            {
                FalhaLogin.CodigoObrigatorio => TypedResults.Json(
                    new ErroIdentidade(CodigoDoisFatoresObrigatorio, "2FA obrigatório: informe o código do app autenticador"),
                    statusCode: StatusCodes.Status401Unauthorized),
                FalhaLogin.CodigoInvalido => TypedResults.Json(
                    new ErroIdentidade(CodigoDoisFatoresObrigatorio, "2FA obrigatório: código inválido, expirado ou já usado"),
                    statusCode: StatusCodes.Status401Unauthorized),
                _ => TypedResults.Unauthorized(),
            };
        })
            .AllowAnonymous()
            .Produces<ErroIdentidade>(StatusCodes.Status401Unauthorized);

        // 2FA do proprio usuario (qualquer perfil logado). Iniciar gera um segredo pendente;
        // confirmar com um codigo dele ativa. Ate confirmar, o login segue sem codigo.
        grupo.MapPost("/2fa/iniciar",
            Results<Ok<DoisFatoresIniciadoResposta>, Conflict<ErroIdentidade>, ForbidHttpResult>
            (ClaimsPrincipal usuario, DoisFatoresService doisFatores) =>
        {
            if (usuario.UsuarioIdDoToken() is not { } id)
                return TypedResults.Forbid();
            var r = doisFatores.Iniciar(id);
            return r.Iniciado is { } i
                ? TypedResults.Ok(new DoisFatoresIniciadoResposta(i.Segredo, i.UriOtpAuth))
                : TypedResults.Conflict(new ErroIdentidade(r.Falha!.Value.ToString(), r.Mensagem!));
        })
            .RequireAuthorization()
            .Produces(StatusCodes.Status401Unauthorized);

        grupo.MapPost("/2fa/confirmar",
            Results<Ok<DoisFatoresResposta>, BadRequest<ErroIdentidade>, Conflict<ErroIdentidade>, ForbidHttpResult>
            (ConfirmarDoisFatoresRequest req, ClaimsPrincipal usuario, DoisFatoresService doisFatores) =>
        {
            if (usuario.UsuarioIdDoToken() is not { } id)
                return TypedResults.Forbid();
            var r = doisFatores.Confirmar(id, req.Codigo);
            if (r.Sucesso)
                return TypedResults.Ok(new DoisFatoresResposta(true));
            var erro = new ErroIdentidade(r.Falha!.Value.ToString(), r.Mensagem!);
            return r.Falha == FalhaDoisFatores.CodigoInvalido ? TypedResults.BadRequest(erro) : TypedResults.Conflict(erro);
        })
            .RequireAuthorization()
            .Produces(StatusCodes.Status401Unauthorized);

        // SO DEV, sem autenticacao: o codigo TOTP atual de um usuario, para testar o login sem app.
        // Fora de Development a rota nem existe.
        if (endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>().IsDevelopment())
        {
            grupo.MapGet("/2fa/codigo-dev",
                Results<Ok<CodigoDevResposta>, NotFound<ErroIdentidade>> (string login, DoisFatoresService doisFatores) =>
                    doisFatores.CodigoAtualDev(login) is { } c
                        ? TypedResults.Ok(new CodigoDevResposta(Usuario.NormalizarLogin(login), c.Codigo, c.ValidoAte))
                        : TypedResults.NotFound(new ErroIdentidade("SemSegredo", "usuário inexistente ou sem 2FA iniciado")))
                .AllowAnonymous()
                .WithTags("Identidade (dev)");
        }

        // Primeiro endpoint protegido: so Gerente e Admin (claim "perfil", o RoleClaimType do token).
        // Sem token: 401. Token de Cliente: 403.
        grupo.MapGet("/clientes", [Authorize(Roles = Perfis.Gestao)] (ClientesConsulta consulta) =>
                TypedResults.Ok(consulta.ListarClientes()
                    .Select(c => new ClienteResposta(c.ClientId, c.Nome, c.Email, c.Cpf, c.CadastradoEm))
                    .ToList()))
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        // Perfil do proprio cliente: o usuario vem do "sub" do token, nunca da query ou do corpo.
        grupo.MapGet("/eu", [Authorize(Roles = Perfis.Cliente)]
            Results<Ok<PerfilClienteResposta>, NotFound<ErroIdentidade>, ForbidHttpResult>
            (ClaimsPrincipal usuario, ClientesConsulta consulta) =>
        {
            if (usuario.UsuarioIdDoToken() is not { } usuarioId)
                return TypedResults.Forbid();

            return consulta.PerfilDoUsuario(usuarioId) is { } p
                ? TypedResults.Ok(new PerfilClienteResposta(p.ClientId, p.Nome, p.Email, p.Cpf, p.ChavePix, p.DataNascimento, p.CadastradoEm))
                : TypedResults.NotFound(new ErroIdentidade("PerfilNaoEncontrado", "perfil de cliente não encontrado"));
        })
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);
    }
}
