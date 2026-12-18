using System.Security.Claims;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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

    /// <summary>Codigo do corpo do 429 quando o 2FA esta bloqueado por excesso de tentativas.</summary>
    public const string CodigoDoisFatoresBloqueado = "DoisFatoresBloqueado";

    /// <summary>
    /// Codigo invalido ou senha incorreta: 400. Bloqueado por tentativas: 429. Usuario inexistente: 404.
    /// Estado errado (ja ativo, nao iniciado, proibido para Admin...): 409.
    /// </summary>
    private static JsonHttpResult<ErroIdentidade> ErroDoisFatores(ResultadoDoisFatores r)
    {
        var status = r.Falha switch
        {
            FalhaDoisFatores.CodigoInvalido or FalhaDoisFatores.SenhaIncorreta => StatusCodes.Status400BadRequest,
            FalhaDoisFatores.Bloqueado => StatusCodes.Status429TooManyRequests,
            FalhaDoisFatores.UsuarioNaoEncontrado => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status409Conflict,
        };
        return TypedResults.Json(new ErroIdentidade(r.Falha!.Value.ToString(), r.Mensagem!), statusCode: status);
    }

    /// <summary>Nome fixo do Data Protection com Postgres. Nunca mudar: os segredos TOTP gravados deixariam de decifrar.</summary>
    public const string NomeAplicacaoDataProtection = "DuplaChance";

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

        // Segredo TOTP cifrado no banco pelo Data Protection. Com Postgres, as chaves ficam no proprio
        // banco da Identidade (tabela data_protection_keys, criada pela migracao da Identidade): sobrevivem
        // a redeploy/restart e valem para todas as instancias. O nome da aplicacao fixa o isolamento das
        // chaves, que por padrao dependeria do caminho da aplicacao no disco.
        // Dev InMemory: comportamento de antes (local padrao do ambiente); o banco some a cada reinicio.
        var dataProtection = services.AddDataProtection();
        if (!config.GetValue<bool>("Banco:EmMemoria"))
            dataProtection.SetApplicationName(NomeAplicacaoDataProtection).PersistKeysToDbContext<IdentidadeDbContext>();
        services.AddSingleton<ProtecaoSegredoTotp>();

        // Rate limit por IP no login (limites na secao LimiteLogin).
        services.Configure<OpcoesLimiteLogin>(config.GetSection(OpcoesLimiteLogin.Secao));
        services.AddLimiteLogin();

        // Esqueci minha senha: token de uso unico + e-mail pelo Brevo (fila em segundo plano) + keep-alive da chave.
        services.Configure<OpcoesLimiteEsqueciSenha>(config.GetSection(OpcoesLimiteEsqueciSenha.Secao));
        services.AddRateLimiter(o => o.AddPolicy<string, LimiteEsqueciSenha>(LimiteEsqueciSenha.Politica));
        services.Configure<OpcoesRedefinicaoSenha>(config.GetSection(OpcoesRedefinicaoSenha.Secao));
        services.Configure<OpcoesEmail>(config.GetSection(OpcoesEmail.Secao));
        services.AddHttpClient(BrevoEmail.NomeHttpClient, http => http.Timeout = TimeSpan.FromSeconds(15));
        services.TryAddSingleton<IEnvioEmail, BrevoEmail>();
        services.AddSingleton<FilaEmail>();
        services.AddHostedService<EnvioEmailEmSegundoPlano>();
        services.AddHostedService<BrevoKeepAlive>();
        services.AddScoped<RedefinicaoSenhaService>();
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
        services.AddSingleton(sp => CarimboCredencial.DoBanco(sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<TimeProvider>()));
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<OpcoesJwt>>((bearer, jwt) =>
            {
                bearer.MapInboundClaims = false; // mantem "sub", "perfil" e "clientId" com esses nomes
                bearer.TokenValidationParameters = AutenticacaoService.ParametrosDeValidacao(jwt.Value);
                // Carimbo de seguranca: token emitido antes de um reset de senha deixa de valer (401).
                bearer.Events = new JwtBearerEvents
                {
                    OnTokenValidated = ctx =>
                    {
                        var carimbos = ctx.HttpContext.RequestServices.GetRequiredService<CarimboCredencial>();
                        if (ctx.Principal is null || !carimbos.Valido(ctx.Principal))
                            ctx.Fail("credencial revogada (senha redefinida)");
                        return Task.CompletedTask;
                    },
                };
            });

        services.Configure<SementesDev>(config.GetSection(SementesDev.Secao));
        services.AddHostedService<SemeadorDev>();
        // Admin inicial de producao (Admin:Email / Admin:Senha, por env): criado no startup se nao existir.
        services.Configure<AdminInicialOpcoes>(config.GetSection(AdminInicialOpcoes.Secao));
        services.AddHostedService<BootstrapAdmin>();
    }

    /// <summary>Resposta unica do /esqueci-senha (nao revela se o e-mail tem conta).</summary>
    public const string MensagemEsqueciSenha =
        "Se o e-mail estiver cadastrado, enviamos um link para redefinir a senha. Confira também a caixa de spam.";

    /// <summary>Categoria do log de cada tentativa de login (IP de cliente resolvido).</summary>
    public const string LogLogin = "DuplaChance.Identidade.Login";

    /// <summary>HttpContext.Items: o X-Forwarded-For como chegou, antes do ForwardedHeaders (Program.cs).</summary>
    public const string ItemXForwardedForRecebido = "XForwardedForRecebido";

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

            var erro = new ErroIdentidade(r.Recusa!.Value.ToString(), r.Mensagem!, r.Campo);
            return r.Recusa is MotivoRecusaCadastro.LoginEmUso or MotivoRecusaCadastro.CpfEmUso
                ? TypedResults.Conflict(erro)
                : TypedResults.BadRequest(erro);
        }).AllowAnonymous();

        grupo.MapPost("/login",
            Results<Ok<TokenResposta>, UnauthorizedHttpResult, JsonHttpResult<ErroIdentidade>>
            (LoginRequest req, AutenticacaoService autenticacao, HttpContext http, ILoggerFactory logs) =>
        {
            // IP de cliente resolvido pelo ForwardedHeaders (o mesmo que chaveia o rate limit), para conferir no
            // 1o deploy que e o do cliente e nao o da infra do proxy. Junto: o X-Forwarded-For como chegou
            // (guardado antes do middleware, que o reescreve) e o IP da conexao (X-Original-For, o salto).
            logs.CreateLogger(LogLogin).LogInformation(
                "Login: tentativa do IP de cliente {IpCliente} (X-Forwarded-For recebido: {XForwardedFor}; conexao de {IpConexao})",
                http.Connection.RemoteIpAddress?.ToString() ?? "desconhecido",
                http.Items[ItemXForwardedForRecebido] as string is { Length: > 0 } recebido ? recebido : "-",
                http.Request.Headers["X-Original-For"].ToString() is { Length: > 0 } conexao ? conexao : "-");
            var r = autenticacao.Autenticar(req.Login, req.Senha, req.Codigo);
            if (r.Token is { } t)
                return TypedResults.Ok(new TokenResposta(
                    t.Token, "Bearer", t.ExpiraEm, t.UsuarioId, t.Perfil.ToString(), t.ClientId));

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
                // Senha certa, mas o 2FA esta travado por excesso de tentativas: 429 com o tempo restante.
                FalhaLogin.Bloqueado => TypedResults.Json(
                    new ErroIdentidade(CodigoDoisFatoresBloqueado, r.Mensagem!),
                    statusCode: StatusCodes.Status429TooManyRequests),
                _ => TypedResults.Unauthorized(),
            };
        })
            .AllowAnonymous()
            .RequireRateLimiting(LimiteLogin.Politica) // 429 por IP; o lockout do 2FA e por usuario
            .Produces<ErroIdentidade>(StatusCodes.Status401Unauthorized)
            .Produces<ErroIdentidade>(StatusCodes.Status429TooManyRequests);

        // Esqueci minha senha: SEMPRE 200 com a mesma mensagem, exista ou nao a conta (o e-mail sai em segundo plano).
        grupo.MapPost("/esqueci-senha", Ok<MensagemResposta> (EsqueciSenhaRequest req, RedefinicaoSenhaService redefinicao) =>
        {
            redefinicao.Solicitar(req.Email);
            return TypedResults.Ok(new MensagemResposta(MensagemEsqueciSenha));
        })
            .AllowAnonymous()
            .RequireRateLimiting(LimiteEsqueciSenha.Politica) // 429 por IP
            .Produces<ErroIdentidade>(StatusCodes.Status429TooManyRequests);

        // Nova senha com o token do link. Token desconhecido/usado: TokenInvalido; vencido: TokenExpirado (400, campo token).
        grupo.MapPost("/redefinir-senha",
            Results<NoContent, BadRequest<ErroIdentidade>> (RedefinirSenhaRequest req, RedefinicaoSenhaService redefinicao) =>
        {
            var r = redefinicao.Redefinir(req.Token, req.NovaSenha);
            return r.Sucesso
                ? TypedResults.NoContent()
                : TypedResults.BadRequest(new ErroIdentidade(r.Falha!.Value.ToString(), r.Mensagem!, r.Campo));
        }).AllowAnonymous();

        // Status do 2FA do proprio usuario (lido do sub do token).
        grupo.MapGet("/2fa/status",
            Results<Ok<DoisFatoresStatusResposta>, NotFound<ErroIdentidade>, ForbidHttpResult>
            (ClaimsPrincipal usuario, DoisFatoresService doisFatores) =>
        {
            if (usuario.UsuarioIdDoToken() is not { } id)
                return TypedResults.Forbid();
            return doisFatores.Ativo(id) is { } ativo
                ? TypedResults.Ok(new DoisFatoresStatusResposta(ativo))
                : TypedResults.NotFound(new ErroIdentidade("UsuarioNaoEncontrado", "usuário não encontrado"));
        })
            .RequireAuthorization()
            .Produces(StatusCodes.Status401Unauthorized);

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

        // Confirmar: ativa e devolve os codigos de recuperacao (so nesta resposta).
        grupo.MapPost("/2fa/confirmar",
            Results<Ok<DoisFatoresResposta>, JsonHttpResult<ErroIdentidade>, ForbidHttpResult>
            (ConfirmarDoisFatoresRequest req, ClaimsPrincipal usuario, DoisFatoresService doisFatores) =>
        {
            if (usuario.UsuarioIdDoToken() is not { } id)
                return TypedResults.Forbid();
            var r = doisFatores.Confirmar(id, req.Codigo);
            return r.Sucesso ? TypedResults.Ok(new DoisFatoresResposta(true, r.CodigosRecuperacao!)) : ErroDoisFatores(r);
        })
            .RequireAuthorization()
            .ProducesErrosDoisFatores();

        // Regenera os codigos de recuperacao (exige um TOTP atual). Os antigos deixam de valer.
        grupo.MapPost("/2fa/codigos-recuperacao",
            Results<Ok<CodigosRecuperacaoResposta>, JsonHttpResult<ErroIdentidade>, ForbidHttpResult>
            (RegenerarCodigosRequest req, ClaimsPrincipal usuario, DoisFatoresService doisFatores) =>
        {
            if (usuario.UsuarioIdDoToken() is not { } id)
                return TypedResults.Forbid();
            var r = doisFatores.RegenerarCodigosRecuperacao(id, req.Codigo);
            return r.Sucesso ? TypedResults.Ok(new CodigosRecuperacaoResposta(r.CodigosRecuperacao!)) : ErroDoisFatores(r);
        })
            .RequireAuthorization()
            .ProducesErrosDoisFatores();

        // O proprio usuario desliga o 2FA: senha atual + codigo (TOTP ou recuperacao).
        grupo.MapPost("/2fa/desativar",
            Results<Ok<DoisFatoresStatusResposta>, JsonHttpResult<ErroIdentidade>, ForbidHttpResult>
            (DesativarDoisFatoresRequest req, ClaimsPrincipal usuario, DoisFatoresService doisFatores) =>
        {
            if (usuario.Ator() is not { } ator)
                return TypedResults.Forbid();
            var r = doisFatores.Desativar(ator.UsuarioId, req.Senha, req.Codigo, ator);
            return r.Sucesso ? TypedResults.Ok(new DoisFatoresStatusResposta(false)) : ErroDoisFatores(r);
        })
            .RequireAuthorization()
            .ProducesErrosDoisFatores();

        // So Admin: reseta o 2FA de outro usuario (perdeu o celular e os codigos).
        grupo.MapPost("/usuarios/{usuarioId:guid}/resetar-2fa", [Authorize(Roles = Perfis.Admin)]
            Results<Ok<DoisFatoresStatusResposta>, JsonHttpResult<ErroIdentidade>, ForbidHttpResult>
            (Guid usuarioId, ClaimsPrincipal usuario, DoisFatoresService doisFatores) =>
        {
            if (usuario.Ator() is not { } admin)
                return TypedResults.Forbid();
            var r = doisFatores.Resetar(usuarioId, admin);
            return r.Sucesso ? TypedResults.Ok(new DoisFatoresStatusResposta(false)) : ErroDoisFatores(r);
        })
            .ProducesErrosDoisFatores()
            .Produces(StatusCodes.Status403Forbidden)
            .Produces<ErroIdentidade>(StatusCodes.Status404NotFound);

        // So ADMIN cria gerente (Gerente nao cria Gerente: sem escalada). A senha vem no corpo e so vira hash; nunca e
        // logada (o log de requisicao nao grava corpo). Auditado (GerenteCriado, com o e-mail).
        grupo.MapPost("/usuarios/gerente", [Authorize(Roles = Perfis.Admin)]
            Results<Created<UsuarioResposta>, BadRequest<ErroIdentidade>, Conflict<ErroIdentidade>, ForbidHttpResult>
            (CriarGerenteRequest req, ClaimsPrincipal usuario, CadastroService cadastro, TimeProvider relogio,
             HttpContext http, ILoggerFactory logs) =>
        {
            if (usuario.Ator() is not { } admin)
                return TypedResults.Forbid();
            var agora = relogio.GetUtcNow();
            var r = cadastro.CadastrarGerente(req.Email, req.Senha, agora);
            if (r.Usuario is not { } u)
            {
                var erro = new ErroIdentidade(r.Recusa!.Value.ToString(), r.Mensagem!, r.Campo);
                return r.Recusa == MotivoRecusaCadastro.LoginEmUso ? TypedResults.Conflict(erro) : TypedResults.BadRequest(erro);
            }
            http.RequestServices.GetService<IRegistroAuditoria>()?.RegistrarAposAcao(new EventoAuditoria(AcaoAuditoria.GerenteCriado, admin, null, null,
                new Dictionary<string, string?> { ["email"] = u.Login, ["usuarioId"] = u.UsuarioId.ToString() }, agora),
                logs.CreateLogger<CadastroService>());
            return TypedResults.Created($"/api/identidade/usuarios/{u.UsuarioId}",
                new UsuarioResposta(u.UsuarioId, u.Login, u.Perfil.ToString(), null, u.CriadoEm));
        })
            .Produces(StatusCodes.Status401Unauthorized);

        grupo.MapGet("/usuarios/gerentes", [Authorize(Roles = Perfis.Admin)] (CadastroService cadastro) =>
                TypedResults.Ok(cadastro.Gerentes().Select(g => new GerenteResposta(g.Id, g.Login, g.CriadoEm, g.TotpAtivo)).ToList()))
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        // So Admin: destrava quem ficou bloqueado por tentativas de codigo.
        grupo.MapPost("/usuarios/{usuarioId:guid}/destravar-2fa", [Authorize(Roles = Perfis.Admin)]
            Results<Ok<DestravarDoisFatoresResposta>, NotFound<ErroIdentidade>>
            (Guid usuarioId, DoisFatoresService doisFatores) =>
                doisFatores.Destravar(usuarioId) is { } estava
                    ? TypedResults.Ok(new DestravarDoisFatoresResposta(estava))
                    : TypedResults.NotFound(new ErroIdentidade("UsuarioNaoEncontrado", "usuário não encontrado")))
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        // ESTRITAMENTE DEV, sem autenticacao: o codigo TOTP atual de um usuario, para testar o login sem
        // app. Expor isto fora de dev anularia o 2FA: a rota nem existe em outros ambientes.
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
                    .Select(c => new ClienteResposta(c.ClientId, c.UsuarioId, c.Nome, c.Email, c.Cpf, c.CadastradoEm))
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
                ? TypedResults.Ok(new PerfilClienteResposta(p.ClientId, p.Nome, p.Email, p.Cpf, p.ChavePix, p.DataNascimento, p.CadastradoEm,
                    p.Celular, EnderecoResposta.De(p.Endereco)))
                : TypedResults.NotFound(new ErroIdentidade("PerfilNaoEncontrado", "perfil de cliente não encontrado"));
        })
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);
    }
}

internal static class ErrosDoisFatoresOpenApi
{
    /// <summary>Documenta as respostas de erro dos endpoints do 2FA no OpenAPI.</summary>
    public static RouteHandlerBuilder ProducesErrosDoisFatores(this RouteHandlerBuilder b) => b
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces<ErroIdentidade>(StatusCodes.Status400BadRequest)
        .Produces<ErroIdentidade>(StatusCodes.Status409Conflict)
        .Produces<ErroIdentidade>(StatusCodes.Status429TooManyRequests);
}
