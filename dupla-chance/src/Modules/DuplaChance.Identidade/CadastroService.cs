using System.Net.Mail;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Identidade;

/// <summary>
/// Dados que o cliente informa no cadastro. Tambem e o corpo do POST /api/identidade/cadastro. Celular e Endereco sao
/// obrigatorios no cadastro (a validacao recusa sem eles); ficam opcionais no tipo so para o JSON antigo ainda
/// desserializar e receber a recusa estruturada em vez de um 400 sem corpo.
/// </summary>
public sealed record DadosCadastroCliente(
    string Login,
    string Senha,
    string Nome,
    string Cpf,
    DateOnly DataNascimento,
    string ChavePix,
    bool AceiteRegulamento,
    string? Celular = null,
    EnderecoCadastro? Endereco = null);

public enum MotivoRecusaCadastro
{
    DadosInvalidos,
    CpfInvalido,
    MenorDeIdade,
    RegulamentoNaoAceito,
    LoginEmUso,
    CpfEmUso,
}

/// <summary>Usuario recem-criado, sem a senha nem o hash.</summary>
public sealed record UsuarioCriado(Guid UsuarioId, string Login, Perfil Perfil, Guid? ClientId, DateTimeOffset CriadoEm);

/// <param name="Campo">Campo do corpo que causou a recusa (nome no JSON: login, senha, nome, cpf, dataNascimento, chavePix,
/// aceiteRegulamento), para o front mostrar a mensagem junto do campo. Null quando nao e de um campo so.</param>
public sealed record ResultadoCadastro(UsuarioCriado? Usuario, MotivoRecusaCadastro? Recusa, string? Mensagem, string? Campo = null)
{
    public bool Sucesso => Usuario is not null;
    internal static ResultadoCadastro Ok(UsuarioCriado u) => new(u, null, null);
    internal static ResultadoCadastro Recusado(MotivoRecusaCadastro motivo, string mensagem, string? campo = null)
        => new(null, motivo, mensagem, campo);
}

/// <summary>Campos do cadastro (nome no JSON), para o Campo da recusa.</summary>
public static class CamposCadastro
{
    public const string Login = "login";
    public const string Senha = "senha";
    public const string Nome = "nome";
    public const string Cpf = "cpf";
    public const string DataNascimento = "dataNascimento";
    public const string ChavePix = "chavePix";
    public const string AceiteRegulamento = "aceiteRegulamento";
    public const string Celular = "celular";
    public const string Cep = "endereco.cep";
    public const string Rua = "endereco.rua";
    public const string Numero = "endereco.numero";
    public const string Complemento = "endereco.complemento";
    public const string Bairro = "endereco.bairro";
    public const string Cidade = "endereco.cidade";
    public const string Estado = "endereco.estado";
}

/// <summary>Mensagens das recusas, em frase legivel (o front mostra como veio quando nao tem uma propria).</summary>
public static class MensagensCadastro
{
    public const string EmailInvalido = "E-mail inválido";
    public static readonly string SenhaCurta = $"A senha precisa de ao menos {CadastroService.TamanhoMinimoSenha} caracteres";
    public const string NomeObrigatorio = "Informe o nome completo";
    public const string ChavePixObrigatoria = "Informe a chave Pix";
    public const string ChavePixInvalida = "Chave Pix inválida: use CPF, CNPJ, e-mail, celular com DDD ou chave aleatória";
    public const string CelularInvalido = "Celular inválido: use DDD + número, ex.: (11) 91234-5678";
    public const string CepInvalido = "CEP inválido";
    public const string RuaObrigatoria = "Informe a rua";
    public const string NumeroObrigatorio = "Informe o número";
    public const string BairroObrigatorio = "Informe o bairro";
    public const string CidadeObrigatoria = "Informe a cidade";
    public const string EstadoInvalido = "Informe o estado (UF)";
    public const string ComplementoLongo = "Complemento muito longo";
    public const string CampoLongo = "Texto muito longo";
    public const string CpfInvalido = "CPF inválido";
    public const string DataNascimentoInvalida = "Data de nascimento inválida";
    public static readonly string MenorDeIdade = $"Você precisa ter {CadastroService.IdadeMinima} anos ou mais para se cadastrar";
    public const string RegulamentoNaoAceito = "É preciso aceitar o regulamento";
    public const string EmailEmUso = "Esse e-mail já está em uso";
    public const string CpfEmUso = "Já existe uma conta com esse CPF";
}

/// <summary>
/// Cadastro de cliente: valida, hasheia a senha e cria Usuario(Cliente) + PerfilCliente numa
/// unica gravacao. O "agora" vem de fora (maioridade e carimbos), nunca do relogio do sistema.
/// </summary>
public sealed class CadastroService
{
    public const int IdadeMinima = 18;
    public const int TamanhoMinimoSenha = 8;
    /// <summary>Data de nascimento mais antiga aceita (anos atras): alem disso e erro de digitacao.</summary>
    public const int IdadeMaximaPlausivel = 120;

    // Data civil do cadastro em Brasilia (UTC-3, sem horario de verao desde 2019), igual ao fechamento.
    private static readonly TimeSpan OffsetBrasilia = TimeSpan.FromHours(-3);

    private readonly IdentidadeDbContext _db;
    private readonly IPasswordHasher<Usuario> _hasher;

    public CadastroService(IdentidadeDbContext db, IPasswordHasher<Usuario>? hasher = null)
    {
        _db = db;
        _hasher = hasher ?? new PasswordHasher<Usuario>();
    }

    public ResultadoCadastro CadastrarCliente(DadosCadastroCliente dados, DateTimeOffset agora)
    {
        if (string.IsNullOrWhiteSpace(dados.Login) || !EmailValido(dados.Login))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, MensagensCadastro.EmailInvalido, CamposCadastro.Login);
        if (string.IsNullOrEmpty(dados.Senha) || dados.Senha.Length < TamanhoMinimoSenha)
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, MensagensCadastro.SenhaCurta, CamposCadastro.Senha);
        if (string.IsNullOrWhiteSpace(dados.Nome))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, MensagensCadastro.NomeObrigatorio, CamposCadastro.Nome);
        if (string.IsNullOrWhiteSpace(dados.ChavePix))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, MensagensCadastro.ChavePixObrigatoria, CamposCadastro.ChavePix);

        var cpf = Cpf.Normalizar(dados.Cpf);
        if (cpf is null)
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.CpfInvalido, MensagensCadastro.CpfInvalido, CamposCadastro.Cpf);

        // Data absurda (no futuro, ou mais de 120 anos atras): invalida, nao "menor de idade".
        if (!DataNascimentoPlausivel(dados.DataNascimento, agora))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, MensagensCadastro.DataNascimentoInvalida, CamposCadastro.DataNascimento);
        if (!MaiorDeIdade(dados.DataNascimento, agora))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.MenorDeIdade, MensagensCadastro.MenorDeIdade, CamposCadastro.DataNascimento);

        // Contato e endereco (depois de CPF e maioridade, que tem codigo proprio): formato da chave Pix, celular, endereco.
        if (!Identidade.ChavePix.Valida(dados.ChavePix))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, MensagensCadastro.ChavePixInvalida, CamposCadastro.ChavePix);

        var celular = Identidade.Celular.Normalizar(dados.Celular);
        if (celular is null)
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, MensagensCadastro.CelularInvalido, CamposCadastro.Celular);
        var (endereco, recusaEndereco) = ValidarEndereco(dados.Endereco);
        if (recusaEndereco is not null)
            return recusaEndereco;

        if (!dados.AceiteRegulamento)
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.RegulamentoNaoAceito, MensagensCadastro.RegulamentoNaoAceito, CamposCadastro.AceiteRegulamento);

        var login = Usuario.NormalizarLogin(dados.Login);
        if (Conflito(login, cpf) is { } conflito)
            return conflito;

        var usuario = CriarUsuario(login, dados.Senha, Perfil.Cliente, agora);
        var perfil = new PerfilCliente(
            usuario.Id, Guid.NewGuid(), dados.Nome.Trim(), cpf, dados.DataNascimento, dados.ChavePix.Trim(), agora,
            celular, endereco);

        _db.Usuarios.Add(usuario);
        _db.PerfisCliente.Add(perfil);
        try
        {
            _db.SaveChanges();
        }
        catch (DbUpdateException)
        {
            // Corrida: outro cadastro com o mesmo login/CPF gravou entre a checagem e o SaveChanges.
            // O indice unico barrou; descarta o que ficou pendurado e responde como duplicado.
            _db.ChangeTracker.Clear();
            if (Conflito(login, cpf) is { } corrida)
                return corrida;
            throw;
        }

        return ResultadoCadastro.Ok(new UsuarioCriado(usuario.Id, usuario.Login, usuario.Perfil, perfil.ClientId, usuario.CriadoEm));
    }

    /// <summary>
    /// Conta de GERENTE criada por um Admin (quem chama garante o perfil Admin): e-mail como login e senha inicial,
    /// hasheada como a do cliente. Recusa e-mail invalido, senha curta e login ja usado (qualquer perfil).
    /// </summary>
    public ResultadoCadastro CadastrarGerente(string? email, string? senha, DateTimeOffset agora)
    {
        if (string.IsNullOrWhiteSpace(email) || !EmailValido(email))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, MensagensCadastro.EmailInvalido, CamposCadastro.Login);
        if (string.IsNullOrEmpty(senha) || senha.Length < TamanhoMinimoSenha)
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, MensagensCadastro.SenhaCurta, CamposCadastro.Senha);

        var login = Usuario.NormalizarLogin(email);
        if (_db.Usuarios.Any(x => x.Login == login))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.LoginEmUso, MensagensCadastro.EmailEmUso, CamposCadastro.Login);

        var usuario = CriarUsuario(login, senha, Perfil.Gerente, agora);
        _db.Usuarios.Add(usuario);
        try
        {
            _db.SaveChanges();
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            if (_db.Usuarios.Any(x => x.Login == login))
                return ResultadoCadastro.Recusado(MotivoRecusaCadastro.LoginEmUso, MensagensCadastro.EmailEmUso, CamposCadastro.Login);
            throw;
        }
        return ResultadoCadastro.Ok(new UsuarioCriado(usuario.Id, usuario.Login, usuario.Perfil, null, usuario.CriadoEm));
    }

    /// <summary>Gerentes cadastrados (para o Admin), do mais antigo ao mais novo.</summary>
    public IReadOnlyList<Usuario> Gerentes()
        => _db.Usuarios.AsNoTracking().Where(u => u.Perfil == Perfil.Gerente).OrderBy(u => u.CriadoEm).ThenBy(u => u.Login).ToList();

    /// <summary>Cria o Usuario com a senha hasheada (sem gravar). Usado tambem na semente de dev.</summary>
    public Usuario CriarUsuario(string loginNormalizado, string senha, Perfil perfil, DateTimeOffset agora)
    {
        var usuario = new Usuario(loginNormalizado, senhaHash: "", perfil, agora);
        usuario.TrocarHash(_hasher.HashPassword(usuario, senha));
        return usuario;
    }

    /// <summary>Maioridade na data civil de Brasilia: completou 18 anos ate hoje (inclusive).</summary>
    public static bool MaiorDeIdade(DateOnly nascimento, DateTimeOffset agora)
    {
        var hoje = DateOnly.FromDateTime(agora.ToOffset(OffsetBrasilia).DateTime);
        return nascimento.AddYears(IdadeMinima) <= hoje;
    }

    /// <summary>
    /// Endereco obrigatorio: CEP (00000-000), rua, numero, bairro, cidade e UF; complemento opcional. Recusa com o campo
    /// ("endereco.cep"...) do primeiro problema.
    /// </summary>
    public static (Endereco? Endereco, ResultadoCadastro? Recusa) ValidarEndereco(EnderecoCadastro? e)
    {
        static ResultadoCadastro Recusa(string mensagem, string campo)
            => ResultadoCadastro.Recusado(MotivoRecusaCadastro.DadosInvalidos, mensagem, campo);
        static string? Texto(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

        var cep = Cep.Normalizar(e?.Cep);
        if (cep is null) return (null, Recusa(MensagensCadastro.CepInvalido, CamposCadastro.Cep));
        var obrigatorios = new (string? Valor, int Max, string Mensagem, string Campo)[]
        {
            (Texto(e!.Rua), Endereco.TamanhoRua, MensagensCadastro.RuaObrigatoria, CamposCadastro.Rua),
            (Texto(e.Numero), Endereco.TamanhoNumero, MensagensCadastro.NumeroObrigatorio, CamposCadastro.Numero),
            (Texto(e.Bairro), Endereco.TamanhoBairro, MensagensCadastro.BairroObrigatorio, CamposCadastro.Bairro),
            (Texto(e.Cidade), Endereco.TamanhoCidade, MensagensCadastro.CidadeObrigatoria, CamposCadastro.Cidade),
        };
        foreach (var (valor, max, mensagem, campo) in obrigatorios)
        {
            if (valor is null) return (null, Recusa(mensagem, campo));
            if (valor.Length > max) return (null, Recusa(MensagensCadastro.CampoLongo, campo));
        }
        var uf = Uf.Normalizar(e.Estado);
        if (uf is null) return (null, Recusa(MensagensCadastro.EstadoInvalido, CamposCadastro.Estado));
        var complemento = Texto(e.Complemento);
        if (complemento is { Length: > Endereco.TamanhoComplemento })
            return (null, Recusa(MensagensCadastro.ComplementoLongo, CamposCadastro.Complemento));

        return (new Endereco(cep, Texto(e.Rua)!, Texto(e.Numero)!, complemento, Texto(e.Bairro)!, Texto(e.Cidade)!, uf), null);
    }

    /// <summary>Nem no futuro nem mais de 120 anos atras (data civil de Brasilia).</summary>
    public static bool DataNascimentoPlausivel(DateOnly nascimento, DateTimeOffset agora)
    {
        var hoje = DateOnly.FromDateTime(agora.ToOffset(OffsetBrasilia).DateTime);
        return nascimento <= hoje && nascimento > hoje.AddYears(-IdadeMaximaPlausivel);
    }

    private ResultadoCadastro? Conflito(string login, string cpf)
    {
        if (_db.Usuarios.Any(x => x.Login == login))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.LoginEmUso, MensagensCadastro.EmailEmUso, CamposCadastro.Login);
        if (_db.PerfisCliente.Any(x => x.Cpf == cpf))
            return ResultadoCadastro.Recusado(MotivoRecusaCadastro.CpfEmUso, MensagensCadastro.CpfEmUso, CamposCadastro.Cpf);
        return null;
    }

    internal static bool EmailValido(string login)
    {
        var texto = login.Trim();
        return texto.Length <= 254
            && MailAddress.TryCreate(texto, out var endereco)
            && endereco.Address == texto
            && endereco.Host.Contains('.');
    }
}
