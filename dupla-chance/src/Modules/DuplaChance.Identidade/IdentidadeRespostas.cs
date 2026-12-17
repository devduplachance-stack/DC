namespace DuplaChance.Identidade;

// DTOs HTTP do modulo Identidade (nao sao contratos entre modulos).
// A ordem dos parametros e a ordem das propriedades no JSON.

/// <summary>
/// Corpo do POST /api/identidade/login. Codigo: TOTP de 6 digitos, obrigatorio so para quem tem 2FA
/// ativo (sem ele, o login responde 401 com codigo "DoisFatoresObrigatorio").
/// </summary>
public sealed record LoginRequest(string Login, string Senha, string? Codigo = null);

/// <summary>Corpo do POST /api/identidade/esqueci-senha.</summary>
public sealed record EsqueciSenhaRequest(string? Email);

/// <summary>Corpo do POST /api/identidade/redefinir-senha: o token do link do e-mail e a senha nova (min. 8).</summary>
public sealed record RedefinirSenhaRequest(string? Token, string? NovaSenha);

/// <summary>Resposta so com uma frase para mostrar ao usuario.</summary>
public sealed record MensagemResposta(string Mensagem);

/// <summary>2FA do usuario logado (GET /api/identidade/2fa/status). Iniciado e nao confirmado: false.</summary>
public sealed record DoisFatoresStatusResposta(bool Ativo);

/// <summary>Corpo do POST /api/identidade/2fa/confirmar.</summary>
public sealed record ConfirmarDoisFatoresRequest(string Codigo);

/// <summary>Segredo pendente do 2FA: cadastre no app autenticador (QR da UriOtpAuth) e confirme com um codigo.</summary>
public sealed record DoisFatoresIniciadoResposta(string Segredo, string UriOtpAuth);

/// <summary>
/// 2FA do usuario depois de confirmar. CodigosRecuperacao: de uso unico, mostrados SO nesta resposta
/// (guarde-os; no servidor ficam apenas os hashes).
/// </summary>
public sealed record DoisFatoresResposta(bool Ativo, IReadOnlyList<string> CodigosRecuperacao);

/// <summary>Corpo do POST /api/identidade/2fa/codigos-recuperacao: um TOTP atual (nao um codigo de recuperacao).</summary>
public sealed record RegenerarCodigosRequest(string Codigo);

/// <summary>Conjunto novo de codigos de recuperacao (os antigos deixaram de valer). Mostrado SO nesta resposta.</summary>
public sealed record CodigosRecuperacaoResposta(IReadOnlyList<string> CodigosRecuperacao);

/// <summary>SO DEV: codigo TOTP atual de um usuario e ate quando ele vale.</summary>
public sealed record CodigoDevResposta(string Login, string Codigo, DateTimeOffset ValidoAte);

/// <summary>
/// Token emitido no login. Envie como "Authorization: Bearer {token}". O 2FA e opcional: quem nao
/// ativou recebe o token so com login e senha, em qualquer perfil.
/// </summary>
public sealed record TokenResposta(
    string Token,
    string Tipo,
    DateTimeOffset ExpiraEm,
    Guid UsuarioId,
    string Perfil,
    Guid? ClientId);

/// <summary>Usuario criado no cadastro (sem senha nem hash).</summary>
public sealed record UsuarioResposta(Guid UsuarioId, string Login, string Perfil, Guid? ClientId, DateTimeOffset CriadoEm);

/// <summary>
/// Corpo de erro dos endpoints da Identidade: Codigo estavel (MotivoRecusaCadastro, DoisFatoresObrigatorio...) para o front
/// mapear, Motivo em frase legivel e, quando a recusa e de um campo so, o Campo (nome no JSON do pedido).
/// </summary>
public sealed record ErroIdentidade(string Codigo, string Motivo, string? Campo = null);

/// <summary>Perfil do cliente logado (GET /api/identidade/eu). CPF so com os 11 digitos.</summary>
public sealed record PerfilClienteResposta(
    Guid ClientId,
    string Nome,
    string Email,
    string Cpf,
    string ChavePix,
    DateOnly DataNascimento,
    DateTimeOffset CadastradoEm,
    string? Celular = null,
    EnderecoResposta? Endereco = null);

/// <summary>Endereco do cliente (CEP so com os 8 digitos, UF em sigla). Null em cadastros anteriores ao campo.</summary>
public sealed record EnderecoResposta(string Cep, string Rua, string Numero, string? Complemento, string Bairro, string Cidade, string Estado)
{
    public static EnderecoResposta? De(Endereco? e)
        => e is null ? null : new(e.Cep, e.Rua, e.Numero, e.Complemento, e.Bairro, e.Cidade, e.Uf);
}

/// <summary>Cliente na lista do painel do gerente (GET /api/identidade/clientes).</summary>
/// <remarks>
/// UsuarioId: o usuario (login) do cliente, para as acoes de conta por usuario (resetar/destravar 2FA).
/// ClientId: a carteira do cliente.
/// </remarks>
public sealed record ClienteResposta(Guid ClientId, Guid UsuarioId, string Nome, string Email, string Cpf, DateTimeOffset CadastradoEm);

/// <summary>Corpo do POST /api/identidade/2fa/desativar: senha atual e um codigo (TOTP ou de recuperacao).</summary>
public sealed record DesativarDoisFatoresRequest(string Senha, string Codigo);

/// <summary>Resultado do destravar: se o usuario estava mesmo bloqueado por tentativas.</summary>
public sealed record DestravarDoisFatoresResposta(bool EstavaBloqueado);

/// <summary>Corpo do POST /api/identidade/usuarios/gerente (so Admin): e-mail (login) e senha inicial.</summary>
public sealed record CriarGerenteRequest(string? Email, string? Senha);

/// <summary>Gerente cadastrado (GET /api/identidade/usuarios/gerentes, so Admin). Nunca traz senha nem hash.</summary>
public sealed record GerenteResposta(Guid UsuarioId, string Email, DateTimeOffset CriadoEm, bool DoisFatoresAtivo);
