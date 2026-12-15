using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Identidade;

/// <summary>
/// Admin inicial (secao "Admin"): em producao, por env (Admin__Email, Admin__Senha). Sem default: sem os
/// dois, nada e criado. A senha so vem do ambiente (secret) e nunca e logada.
/// </summary>
public sealed class AdminInicialOpcoes
{
    public const string Secao = "Admin";

    public string? Email { get; set; }
    public string? Senha { get; set; }
}

/// <summary>
/// Em QUALQUER ambiente, no startup (depois das migracoes): se Admin:Email e Admin:Senha estiverem
/// configurados e ainda nao existir usuario com esse login, cria um usuario Admin com essa senha. Ja
/// existindo, nao mexe em nada (nem na senha: trocar senha e pela aplicacao, nao pelo redeploy). Os
/// usuarios fixos de dev continuam no SemeadorDev (so Development). Falha aqui nao derruba a API: loga.
/// </summary>
internal sealed class BootstrapAdmin : IHostedService
{
    private readonly IServiceProvider _sp;
    private readonly IOptions<AdminInicialOpcoes> _opcoes;
    private readonly IHostEnvironment _ambiente;
    private readonly TimeProvider _relogio;
    private readonly ILogger<BootstrapAdmin> _log;

    public BootstrapAdmin(
        IServiceProvider sp, IOptions<AdminInicialOpcoes> opcoes, IHostEnvironment ambiente, TimeProvider relogio,
        ILogger<BootstrapAdmin> log)
    {
        _sp = sp;
        _opcoes = opcoes;
        _ambiente = ambiente;
        _relogio = relogio;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            Criar();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Admin inicial: falha ao criar (a API segue no ar; confira o banco e Admin__Email)");
        }
        return Task.CompletedTask;
    }

    /// <summary>Resultado, para os testes: criado, ja existia, nao configurado ou invalido.</summary>
    internal string Criar()
    {
        var o = _opcoes.Value;
        if (string.IsNullOrWhiteSpace(o.Email) || string.IsNullOrEmpty(o.Senha))
        {
            if (!_ambiente.IsDevelopment())
                _log.LogWarning("Admin inicial: Admin__Email/Admin__Senha nao configurados; nenhum admin criado no startup");
            return "nao-configurado";
        }
        if (!CadastroService.EmailValido(o.Email))
        {
            _log.LogError("Admin inicial: Admin__Email nao e um e-mail valido; nenhum admin criado");
            return "invalido";
        }
        if (o.Senha.Length < CadastroService.TamanhoMinimoSenha)
        {
            _log.LogError("Admin inicial: Admin__Senha com menos de {Minimo} caracteres; nenhum admin criado",
                CadastroService.TamanhoMinimoSenha);
            return "invalido";
        }

        using var escopo = _sp.CreateScope();
        var db = escopo.ServiceProvider.GetRequiredService<IdentidadeDbContext>();
        var login = Usuario.NormalizarLogin(o.Email);
        if (db.Usuarios.Any(u => u.Login == login))
        {
            _log.LogInformation("Admin inicial: {Login} ja existe; nada a fazer", login);
            return "existente";
        }

        var cadastro = escopo.ServiceProvider.GetRequiredService<CadastroService>();
        db.Usuarios.Add(cadastro.CriarUsuario(login, o.Senha, Perfil.Admin, _relogio.GetUtcNow()));
        db.SaveChanges();
        _log.LogWarning("Admin inicial: usuario {Login} (Admin) criado a partir do ambiente", login);
        return "criado";
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
