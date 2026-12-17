using DuplaChance.Identidade;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Tests;

// Regras de contato do cadastro no servidor: celular, CEP, UF, endereco e formato da chave Pix.
public sealed class ContatoTests
{
    [Theory]
    [InlineData("(11) 91234-5678", "11912345678")]
    [InlineData("11912345678", "11912345678")]
    [InlineData("+55 21 98765-4321", "21987654321")]
    [InlineData(" 85 9 8888-7777 ", "85988887777")]
    public void Celular_valido_normaliza_para_11_digitos(string entrada, string esperado)
        => Celular.Normalizar(entrada).Should().Be(esperado);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("(11) 1234-5678")]   // fixo (10 digitos)
    [InlineData("(11) 81234-5678")]  // sem o 9
    [InlineData("(10) 91234-5678")]  // DDD 10 nao existe
    [InlineData("(20) 91234-5678")]  // DDD 20 nao existe
    [InlineData("(11) 9123a-5678")]  // letra
    [InlineData("+1 11 91234-5678")] // outro pais
    [InlineData("119123456789")]     // 12 digitos
    public void Celular_invalido(string? entrada) => Celular.Normalizar(entrada).Should().BeNull();

    [Theory]
    [InlineData("01310-100", "01310100")]
    [InlineData("01310100", "01310100")]
    [InlineData(" 60175-047 ", "60175047")]
    public void Cep_valido(string entrada, string esperado) => Cep.Normalizar(entrada).Should().Be(esperado);

    [Theory]
    [InlineData(null)]
    [InlineData("0131-0100")]
    [InlineData("0131010")]
    [InlineData("013101000")]
    [InlineData("0131a100")]
    [InlineData("00000-000")]
    public void Cep_invalido(string? entrada) => Cep.Normalizar(entrada).Should().BeNull();

    [Fact]
    public void Uf_aceita_as_27_siglas_em_qualquer_caixa()
    {
        Uf.Siglas.Should().HaveCount(27);
        Uf.Normalizar(" sp ").Should().Be("SP");
        Uf.Normalizar("XX").Should().BeNull();
        Uf.Normalizar("São Paulo").Should().BeNull();
    }

    [Theory]
    [InlineData("529.982.247-25", TipoChavePix.Cpf)]
    [InlineData("52998224725", TipoChavePix.Cpf)]
    [InlineData("11.222.333/0001-81", TipoChavePix.Cnpj)]
    [InlineData("11222333000181", TipoChavePix.Cnpj)]
    [InlineData("ana@email.com", TipoChavePix.Email)]
    [InlineData("(11) 91234-5678", TipoChavePix.Celular)]
    [InlineData("+55 11 91234-5678", TipoChavePix.Celular)]
    [InlineData("123e4567-e89b-42d3-a456-426614174000", TipoChavePix.Aleatoria)]
    public void Chave_pix_valida_por_tipo(string chave, TipoChavePix tipo) => ChavePix.Tipo(chave).Should().Be(tipo);

    [Theory]
    [InlineData("pix")]
    [InlineData("minha-chave")]
    [InlineData("ana@")]
    [InlineData("529.982.247-24")]      // CPF com DV errado (e nao e celular)
    [InlineData("11.222.333/0001-82")]  // CNPJ com DV errado
    [InlineData("(11) 1234-5678")]      // fixo nao e chave Pix
    [InlineData("123e4567e89b42d3a456426614174000")] // UUID sem hifens
    [InlineData("   ")]
    public void Chave_pix_invalida(string chave) => ChavePix.Valida(chave).Should().BeFalse();

    [Fact]
    public void Endereco_completo_normaliza_e_complemento_e_opcional()
    {
        var (e, recusa) = CadastroService.ValidarEndereco(new EnderecoCadastro(" 01310-100 ", " Av. Paulista ", "1000", "  ", "Bela Vista", "São Paulo", "sp"));
        recusa.Should().BeNull();
        e.Should().Be(new Endereco("01310100", "Av. Paulista", "1000", null, "Bela Vista", "São Paulo", "SP"));
    }

    public static TheoryData<EnderecoCadastro?, string> EnderecosInvalidos => new()
    {
        { null, "endereco.cep" },
        { new("1234", "Rua", "1", null, "B", "C", "SP"), "endereco.cep" },
        { new("01310-100", " ", "1", null, "B", "C", "SP"), "endereco.rua" },
        { new("01310-100", "Rua", "", null, "B", "C", "SP"), "endereco.numero" },
        { new("01310-100", "Rua", "1", null, null, "C", "SP"), "endereco.bairro" },
        { new("01310-100", "Rua", "1", null, "B", "", "SP"), "endereco.cidade" },
        { new("01310-100", "Rua", "1", null, "B", "C", "XX"), "endereco.estado" },
        { new("01310-100", "Rua", "1", new string('x', 101), "B", "C", "SP"), "endereco.complemento" },
        { new("01310-100", new string('x', 201), "1", null, "B", "C", "SP"), "endereco.rua" },
    };

    [Theory]
    [MemberData(nameof(EnderecosInvalidos))]
    public void Endereco_invalido_recusa_no_campo_certo(EnderecoCadastro? endereco, string campo)
    {
        var (e, recusa) = CadastroService.ValidarEndereco(endereco);
        e.Should().BeNull();
        recusa!.Recusa.Should().Be(MotivoRecusaCadastro.DadosInvalidos);
        recusa.Campo.Should().Be(campo);
        recusa.Mensagem.Should().NotBeNullOrWhiteSpace();
    }
}
