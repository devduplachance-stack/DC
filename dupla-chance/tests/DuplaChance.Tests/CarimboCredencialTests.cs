using System.Security.Claims;
using DuplaChance.Identidade;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

public sealed class CarimboCredencialTests
{
    private static ClaimsPrincipal Principal(Guid sub, string? cv) =>
        new(new ClaimsIdentity(
            new[] { new Claim("sub", sub.ToString()) }
                .Concat(cv is null ? [] : new[] { new Claim(CarimboCredencial.Claim, cv) }), "teste"));

    [Fact]
    public void Token_sem_claim_vale_como_versao_zero()
    {
        var id = Guid.NewGuid();
        var carimbo = new CarimboCredencial(_ => 0, TimeProvider.System);

        carimbo.Valido(Principal(id, null)).Should().BeTrue();
        carimbo.Valido(Principal(id, "0")).Should().BeTrue();
        carimbo.Valido(Principal(id, "1")).Should().BeFalse();
        carimbo.Valido(Principal(id, "lixo")).Should().BeFalse();
    }

    [Fact]
    public void Atualizar_vale_na_hora_e_o_cache_evita_consulta_por_requisicao()
    {
        var id = Guid.NewGuid();
        var consultas = 0;
        var relogio = new RelogioFixo(DateTimeOffset.UtcNow);
        var carimbo = new CarimboCredencial(_ => { consultas++; return 0; }, relogio);

        carimbo.Valido(Principal(id, "0")).Should().BeTrue();
        carimbo.Valido(Principal(id, "0")).Should().BeTrue();
        consultas.Should().Be(1);

        carimbo.Atualizar(id, 1);
        carimbo.Valido(Principal(id, "0")).Should().BeFalse();
        carimbo.Valido(Principal(id, "1")).Should().BeTrue();
        consultas.Should().Be(1);

        relogio.Agora += CarimboCredencial.Validade + TimeSpan.FromSeconds(1);
        carimbo.Valido(Principal(id, "0")).Should().BeTrue("passada a validade, recarrega do banco");
        consultas.Should().Be(2);
    }

    [Fact]
    public void Usuario_desconhecido_ou_sem_sub_e_rejeitado()
    {
        var carimbo = new CarimboCredencial(_ => null, TimeProvider.System);

        carimbo.Valido(Principal(Guid.NewGuid(), "0")).Should().BeFalse();
        carimbo.Valido(new ClaimsPrincipal(new ClaimsIdentity())).Should().BeFalse();
    }
}
