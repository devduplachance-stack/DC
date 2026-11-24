namespace DuplaChance.Identidade;

// DTOs HTTP do modulo Identidade (nao sao contratos entre modulos).
// A ordem dos parametros e a ordem das propriedades no JSON.

/// <summary>Corpo do POST /api/identidade/login.</summary>
public sealed record LoginRequest(string Login, string Senha);

/// <summary>Token emitido no login. Envie como "Authorization: Bearer {token}".</summary>
public sealed record TokenResposta(
    string Token,
    string Tipo,
    DateTimeOffset ExpiraEm,
    Guid UsuarioId,
    string Perfil,
    Guid? ClientId);

/// <summary>Usuario criado no cadastro (sem senha nem hash).</summary>
public sealed record UsuarioResposta(Guid UsuarioId, string Login, string Perfil, Guid? ClientId, DateTimeOffset CriadoEm);

/// <summary>Corpo de erro dos endpoints da Identidade. Codigo = MotivoRecusaCadastro.</summary>
public sealed record ErroIdentidade(string Codigo, string Motivo);

/// <summary>Perfil do cliente logado (GET /api/identidade/eu). CPF so com os 11 digitos.</summary>
public sealed record PerfilClienteResposta(
    Guid ClientId,
    string Nome,
    string Email,
    string Cpf,
    string ChavePix,
    DateOnly DataNascimento,
    DateTimeOffset CadastradoEm);

/// <summary>Cliente na lista do painel do gerente (GET /api/identidade/clientes).</summary>
public sealed record ClienteResposta(Guid ClientId, string Nome, string Email, string Cpf, DateTimeOffset CadastradoEm);
