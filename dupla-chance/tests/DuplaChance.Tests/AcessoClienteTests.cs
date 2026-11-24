using System.Security.Claims;
using DuplaChance.Identidade;
using DuplaChance.Seguranca;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// Regra "dono OU Gerente/Admin" (saldo) e o filtro forcado da listagem de bilhetes.
public sealed class AcessoClienteTests
{
    private static readonly Guid Ana = Guid.Parse("98ca156a-cf7c-49ce-813b-3b6f887b6a35");
    private static readonly Guid Bruno = Guid.Parse("2f7133db-4dfb-48a4-93e0-f4f800499234");

    /// <summary>Usuario como o JwtBearer monta a partir do token (MapInboundClaims = false).</summary>
    private static ClaimsPrincipal Usuario(string perfil, Guid? clientId = null)
    {
        var claims = new List<Claim> { new(ClaimsDuplaChance.Sub, Guid.NewGuid().ToString()), new(ClaimsDuplaChance.Perfil, perfil) };
        if (clientId is { } c)
            claims.Add(new Claim(ClaimsDuplaChance.ClientId, c.ToString()));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer", ClaimsDuplaChance.Sub, ClaimsDuplaChance.Perfil));
    }

    private static readonly ClaimsPrincipal Anonimo = new(new ClaimsIdentity());

    // --- dono OU gestao ---

    [Fact]
    public void Dono_acessa_o_proprio_cliente()
    {
        Usuario(Perfis.Cliente, Ana).PodeAcessarCliente(Ana).Should().BeTrue();
    }

    [Fact]
    public void Outro_cliente_e_barrado()
    {
        Usuario(Perfis.Cliente, Bruno).PodeAcessarCliente(Ana).Should().BeFalse();
    }

    [Theory]
    [InlineData(Perfis.Gerente)]
    [InlineData(Perfis.Admin)]
    public void Gerente_e_admin_acessam_qualquer_cliente(string perfil)
    {
        Usuario(perfil).PodeAcessarCliente(Ana).Should().BeTrue();
        Usuario(perfil).PodeAcessarCliente(Bruno).Should().BeTrue();
    }

    [Fact]
    public void Cliente_sem_claim_clientId_e_barrado()
    {
        Usuario(Perfis.Cliente).PodeAcessarCliente(Ana).Should().BeFalse();
    }

    [Fact]
    public void ClientId_so_vale_no_token_de_Cliente()
    {
        // Um Gerente com clientId no token (nao deveria acontecer) nao vira "dono" por isso.
        Usuario(Perfis.Gerente, Ana).ClientIdDoToken().Should().BeNull();
        Usuario(Perfis.Cliente, Ana).ClientIdDoToken().Should().Be(Ana);
    }

    [Fact]
    public void ClientId_invalido_no_token_e_ignorado()
    {
        var usuario = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimsDuplaChance.Perfil, Perfis.Cliente), new Claim(ClaimsDuplaChance.ClientId, "nao-e-guid") }, "Bearer"));

        usuario.ClientIdDoToken().Should().BeNull();
        usuario.PodeAcessarCliente(Ana).Should().BeFalse();
    }

    [Fact]
    public void Sem_autenticacao_nao_acessa()
    {
        Anonimo.PodeAcessarCliente(Ana).Should().BeFalse();
    }

    [Fact]
    public void UsuarioId_vem_do_sub_do_token()
    {
        var id = Guid.NewGuid();
        var usuario = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimsDuplaChance.Sub, id.ToString()) }, "Bearer"));

        usuario.UsuarioIdDoToken().Should().Be(id);
        Anonimo.UsuarioIdDoToken().Should().BeNull();
    }

    // --- filtro da listagem (GET /api/bilhetes) ---

    [Fact]
    public void Cliente_sempre_recebe_o_proprio_filtro_ignorando_o_pedido()
    {
        var ana = Usuario(Perfis.Cliente, Ana);

        ana.FiltroDeCliente(null).Should().Be(new FiltroDeCliente(true, Ana));
        ana.FiltroDeCliente(Bruno).Should().Be(new FiltroDeCliente(true, Ana));
    }

    [Theory]
    [InlineData(Perfis.Gerente)]
    [InlineData(Perfis.Admin)]
    public void Gestao_usa_o_filtro_pedido_ou_lista_todos(string perfil)
    {
        Usuario(perfil).FiltroDeCliente(Bruno).Should().Be(new FiltroDeCliente(true, Bruno));
        Usuario(perfil).FiltroDeCliente(null).Should().Be(new FiltroDeCliente(true, null));
    }

    [Fact]
    public void Sem_perfil_reconhecido_o_filtro_e_negado()
    {
        Usuario(Perfis.Cliente).FiltroDeCliente(Ana).Should().Be(FiltroDeCliente.Negado);
        Anonimo.FiltroDeCliente(null).Should().Be(FiltroDeCliente.Negado);
    }

    [Fact]
    public void Perfis_texto_batem_com_o_enum_que_vai_no_token()
    {
        // O token grava Perfil.ToString(); [Authorize(Roles)] compara com estas constantes.
        Perfis.Admin.Should().Be(nameof(Perfil.Admin));
        Perfis.Gerente.Should().Be(nameof(Perfil.Gerente));
        Perfis.Cliente.Should().Be(nameof(Perfil.Cliente));
    }
}
