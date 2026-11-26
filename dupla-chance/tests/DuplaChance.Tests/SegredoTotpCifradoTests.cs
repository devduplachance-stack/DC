using DuplaChance.Identidade;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// O segredo TOTP vai cifrado para o banco (Data Protection) e o codigo continua validando depois
// de cifrar e decifrar. Relogio fixo.
public sealed class SegredoTotpCifradoTests : IDisposable
{
    private const string Login = "gerente@exemplo.com";
    private const string Senha = "Gerente@dev123";
    private static readonly DateTimeOffset Inicio = new(2026, 11, 26, 15, 0, 10, TimeSpan.Zero);

    private static readonly OpcoesJwt Jwt = new()
    {
        Emissor = "dupla-chance-api",
        Audiencia = "dupla-chance",
        Chave = "chave-de-teste-com-pelo-menos-32-bytes!!",
        ValidadeMinutos = 60,
    };

    private readonly IdentidadeDbTeste _banco = new();
    private readonly RelogioFixo _relogio = new(Inicio);

    public void Dispose() => _banco.Dispose();

    private DoisFatoresService Servico() => new(_banco.NovoContexto(), _relogio);

    private Guid CriarUsuario()
    {
        using var db = _banco.NovoContexto();
        var u = new CadastroService(db).CriarUsuario(Login, Senha, Perfil.Gerente, Inicio);
        db.Usuarios.Add(u);
        db.SaveChanges();
        return u.Id;
    }

    /// <summary>O valor cru da coluna, direto do SQLite (sem passar pela entidade).</summary>
    private string? ColunaTotpSegredo(Guid id)
    {
        using var db = _banco.NovoContexto();
        return db.Database
            .SqlQueryRaw<string>("SELECT \"TotpSegredo\" AS \"Value\" FROM usuario WHERE \"Id\" = {0}", id)
            .AsEnumerable()
            .Single();
    }

    [Fact]
    public void Segredo_e_gravado_cifrado_e_a_coluna_nao_tem_o_base32()
    {
        var id = CriarUsuario();

        var segredo = Servico().Iniciar(id).Iniciado!.Segredo;

        var coluna = ColunaTotpSegredo(id);
        coluna.Should().NotBeNullOrEmpty();
        coluna.Should().NotContain(segredo);
        coluna!.Length.Should().BeGreaterThan(segredo.Length);
        ProtecaoSegredoTotp.EmMemoria.Revelar(coluna).Should().Be(segredo);
    }

    [Fact]
    public void TOTP_valida_depois_de_cifrar_e_decifrar_na_confirmacao_e_no_login()
    {
        var id = CriarUsuario();
        var segredo = Servico().Iniciar(id).Iniciado!.Segredo;

        Servico().Confirmar(id, CodigoTotp.Gerar(segredo, _relogio.Agora)).Sucesso.Should().BeTrue();
        _relogio.Agora = _relogio.Agora.AddSeconds(30);

        var login = new AutenticacaoService(_banco.NovoContexto(), Options.Create(Jwt), _relogio)
            .Autenticar(Login, Senha, CodigoTotp.Gerar(segredo, _relogio.Agora));
        login.Sucesso.Should().BeTrue();
    }

    [Fact]
    public void Codigo_dev_decifra_o_segredo()
    {
        var id = CriarUsuario();
        var segredo = Servico().Iniciar(id).Iniciado!.Segredo;

        Servico().CodigoAtualDev(Login)!.Value.Codigo.Should().Be(CodigoTotp.Gerar(segredo, _relogio.Agora));
    }

    [Fact]
    public void Segredo_que_nao_decifra_vira_codigo_invalido_sem_derrubar()
    {
        // Simula a chave perdida (reinicio sem store persistente): outro provedor nao decifra.
        var id = CriarUsuario();
        var segredo = Servico().Iniciar(id).Iniciado!.Segredo;
        var outraChave = new ProtecaoSegredoTotp(new EphemeralDataProtectionProvider());

        var r = new DoisFatoresService(_banco.NovoContexto(), _relogio, protecao: outraChave)
            .Confirmar(id, CodigoTotp.Gerar(segredo, _relogio.Agora));

        r.Falha.Should().Be(FalhaDoisFatores.CodigoInvalido);
        outraChave.Revelar(ColunaTotpSegredo(id)).Should().BeNull();
        ProtecaoSegredoTotp.EmMemoria.Revelar("lixo-que-nao-e-cifra").Should().BeNull();
        ProtecaoSegredoTotp.EmMemoria.Revelar(null).Should().BeNull();
    }
}
