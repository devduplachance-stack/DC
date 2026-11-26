using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Identidade;

/// <summary>Usuarios fixos de dev (secao "Identidade:SementesDev"). So valem em Development.</summary>
public sealed class SementesDev
{
    public const string Secao = "Identidade:SementesDev";

    public List<UsuarioSemente> Usuarios { get; set; } = new();

    public sealed class UsuarioSemente
    {
        public string Login { get; set; } = "";
        public string Senha { get; set; } = "";
        public Perfil Perfil { get; set; }
        /// <summary>Segredo TOTP fixo de dev (base32). Preenchido: o usuario ja nasce com 2FA ativo.</summary>
        public string? TotpSegredo { get; set; }
    }
}

/// <summary>
/// SO EM DEVELOPMENT: no startup, cria os usuarios de SementesDev (Admin e Gerente) que ainda nao
/// existirem, para testar as acoes do gerente. Fora de dev nao faz nada.
/// </summary>
internal sealed class SemeadorDev : IHostedService
{
    private readonly IServiceProvider _sp;
    private readonly IHostEnvironment _ambiente;
    private readonly IOptions<SementesDev> _sementes;
    private readonly TimeProvider _relogio;
    private readonly ILogger<SemeadorDev> _log;

    public SemeadorDev(
        IServiceProvider sp, IHostEnvironment ambiente, IOptions<SementesDev> sementes, TimeProvider relogio, ILogger<SemeadorDev> log)
    {
        _sp = sp;
        _ambiente = ambiente;
        _sementes = sementes;
        _relogio = relogio;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_ambiente.IsDevelopment())
            return Task.CompletedTask;

        try
        {
            using var escopo = _sp.CreateScope();
            var db = escopo.ServiceProvider.GetRequiredService<IdentidadeDbContext>();
            var cadastro = escopo.ServiceProvider.GetRequiredService<CadastroService>();
            var protecao = escopo.ServiceProvider.GetRequiredService<ProtecaoSegredoTotp>();
            foreach (var s in _sementes.Value.Usuarios)
            {
                var login = Usuario.NormalizarLogin(s.Login);
                if (db.Usuarios.Any(x => x.Login == login))
                    continue;
                var usuario = cadastro.CriarUsuario(login, s.Senha, s.Perfil, _relogio.GetUtcNow());
                if (!string.IsNullOrWhiteSpace(s.TotpSegredo))
                {
                    usuario.IniciarTotp(s.TotpSegredo.Trim(), protecao); // segredo logico fixo, gravado cifrado
                    usuario.AtivarTotp();
                }
                db.Usuarios.Add(usuario);
                _log.LogInformation("Identidade (dev): usuario {Login} ({Perfil}) semeado{DoisFatores}",
                    login, s.Perfil, usuario.TotpAtivo ? " com 2FA" : "");
            }
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            // Ex.: Banco:EmMemoria = false com a migracao da Identidade ainda nao aplicada.
            // A API sobe mesmo assim; so faltam os usuarios de dev.
            _log.LogWarning(ex, "Identidade (dev): nao foi possivel semear os usuarios de dev");
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
