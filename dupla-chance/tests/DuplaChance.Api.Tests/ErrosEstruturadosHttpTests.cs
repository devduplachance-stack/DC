using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Xunit;

namespace DuplaChance.Api.Tests;

// Erro estruturado: todo erro de negocio/requisicao devolve { codigo, motivo } (e campo, quando e de um campo so), nunca
// um 400 sem corpo nem a stack. O front mapeia o codigo (e o campo) numa frase amigavel.
[Collection(ColecaoApi.Nome)]
public sealed class ErrosEstruturadosHttpTests
{
    private const string Rota = "/api/identidade/cadastro";
    private readonly ApiFixture _api;

    public ErrosEstruturadosHttpTests(ApiFixture api) => _api = api;

    private static Dictionary<string, object?> Valido()
    {
        var email = $"cadastro-{Guid.NewGuid():N}@teste.dev";
        return new()
        {
            ["login"] = email,
            ["senha"] = "senha-forte-123",
            ["nome"] = "Cliente de Teste",
            ["cpf"] = ApiFixture.CpfAleatorio(),
            ["dataNascimento"] = "1990-01-01",
            ["chavePix"] = email,
            ["aceiteRegulamento"] = true,
            ["celular"] = ApiFixture.Celular,
            ["endereco"] = new Dictionary<string, object?>
            {
                ["cep"] = "01310-100", ["rua"] = "Avenida Paulista", ["numero"] = "1000", ["complemento"] = null,
                ["bairro"] = "Bela Vista", ["cidade"] = "São Paulo", ["estado"] = "SP",
            },
        };
    }

    private static Dictionary<string, object?> Com(string campo, object? valor)
    {
        var d = Valido();
        d[campo] = valor;
        return d;
    }

    private async Task<(HttpStatusCode Status, string? Codigo, string? Motivo, string? Campo, string Bruto)> Enviar(HttpContent corpo)
    {
        var r = await _api.Http().PostAsync(Rota, corpo);
        var bruto = await r.Content.ReadAsStringAsync();
        bruto.Should().NotBeNullOrWhiteSpace("erro sempre com corpo");
        bruto.Should().NotContainAny("Exception", "   at ", "StackTrace");
        var json = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(bruto);
        string? Ler(string p) => json.TryGetProperty(p, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
        return (r.StatusCode, Ler("codigo"), Ler("motivo"), Ler("campo"), bruto);
    }

    private Task<(HttpStatusCode Status, string? Codigo, string? Motivo, string? Campo, string Bruto)> Enviar(object corpo)
        => Enviar(JsonContent.Create(corpo));

    public static TheoryData<string, object?, string, string, string> Recusas => new()
    {
        { "cpf", "123.456.789-00", "CpfInvalido", "CPF inválido", "cpf" },
        { "dataNascimento", DateTime.UtcNow.AddYears(-17).ToString("yyyy-MM-dd"), "MenorDeIdade", "Você precisa ter 18 anos ou mais para se cadastrar", "dataNascimento" },
        { "dataNascimento", DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd"), "DadosInvalidos", "Data de nascimento inválida", "dataNascimento" },
        { "dataNascimento", "1800-01-01", "DadosInvalidos", "Data de nascimento inválida", "dataNascimento" },
        { "senha", "curta", "DadosInvalidos", "A senha precisa de ao menos 8 caracteres", "senha" },
        { "login", "sem-arroba", "DadosInvalidos", "E-mail inválido", "login" },
        { "nome", "  ", "DadosInvalidos", "Informe o nome completo", "nome" },
        { "chavePix", "", "DadosInvalidos", "Informe a chave Pix", "chavePix" },
        { "aceiteRegulamento", false, "RegulamentoNaoAceito", "É preciso aceitar o regulamento", "aceiteRegulamento" },
    };

    [Theory]
    [MemberData(nameof(Recusas))]
    public async Task Cadastro_recusado_devolve_codigo_motivo_legivel_e_campo(string campo, object? valor, string codigo, string motivo, string campoEsperado)
    {
        var r = await Enviar(Com(campo, valor));

        r.Status.Should().Be(HttpStatusCode.BadRequest, r.Bruto);
        (r.Codigo, r.Motivo, r.Campo).Should().Be((codigo, motivo, campoEsperado));
    }

    public static TheoryData<string, object?, string, string> RecusasContato => new()
    {
        { "celular", null, "Celular inválido: use DDD + número, ex.: (11) 91234-5678", "celular" },
        { "celular", "(11) 1234-5678", "Celular inválido: use DDD + número, ex.: (11) 91234-5678", "celular" },
        { "endereco", null, "CEP inválido", "endereco.cep" },
        { "endereco.cep", "1234-567", "CEP inválido", "endereco.cep" },
        { "endereco.rua", " ", "Informe a rua", "endereco.rua" },
        { "endereco.numero", "", "Informe o número", "endereco.numero" },
        { "endereco.bairro", null, "Informe o bairro", "endereco.bairro" },
        { "endereco.cidade", "", "Informe a cidade", "endereco.cidade" },
        { "endereco.estado", "XX", "Informe o estado (UF)", "endereco.estado" },
        { "chavePix", "pix", "Chave Pix inválida: use CPF, CNPJ, e-mail, celular com DDD ou chave aleatória", "chavePix" },
        { "chavePix", "(11) 1234-5678", "Chave Pix inválida: use CPF, CNPJ, e-mail, celular com DDD ou chave aleatória", "chavePix" },
    };

    [Theory]
    [MemberData(nameof(RecusasContato))]
    public async Task Cadastro_sem_celular_endereco_ou_com_Pix_invalido_e_recusado_com_erro_estruturado(
        string caminho, object? valor, string motivo, string campo)
    {
        var dados = Valido();
        if (caminho.StartsWith("endereco.", StringComparison.Ordinal))
            ((Dictionary<string, object?>)dados["endereco"]!)[caminho["endereco.".Length..]] = valor;
        else
            dados[caminho] = valor;

        var r = await Enviar(dados);

        r.Status.Should().Be(HttpStatusCode.BadRequest, r.Bruto);
        (r.Codigo, r.Motivo, r.Campo).Should().Be(("DadosInvalidos", motivo, campo));
    }

    [Fact]
    public async Task Cadastro_com_celular_e_endereco_grava_e_o_perfil_devolve_normalizado()
    {
        var dados = Valido();
        var r = await _api.Http().PostAsJsonAsync(Rota, dados);
        r.StatusCode.Should().Be(HttpStatusCode.Created, await r.Content.ReadAsStringAsync());

        var token = await _api.EntrarAsync((string)dados["login"]!, (string)dados["senha"]!);
        var eu = await ApiFixture.LerAsync(await _api.Http(token).GetAsync("/api/identidade/eu"));
        eu.GetProperty("celular").GetString().Should().Be("11912345678");
        var e = eu.GetProperty("endereco");
        (e.GetProperty("cep").GetString(), e.GetProperty("rua").GetString(), e.GetProperty("numero").GetString(),
            e.GetProperty("bairro").GetString(), e.GetProperty("cidade").GetString(), e.GetProperty("estado").GetString())
            .Should().Be(("01310100", "Avenida Paulista", "1000", "Bela Vista", "São Paulo", "SP"));
        e.GetProperty("complemento").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task Campo_aninhado_que_nao_converte_devolve_o_caminho_completo()
    {
        var dados = Valido();
        ((Dictionary<string, object?>)dados["endereco"]!)["cep"] = 1234; // numero onde vai texto
        var r = await Enviar(dados);

        r.Status.Should().Be(HttpStatusCode.BadRequest, r.Bruto);
        (r.Codigo, r.Campo).Should().Be(("RequisicaoInvalida", "endereco.cep"));
    }

    [Fact]
    public async Task Email_e_CPF_em_uso_viram_409_com_codigo_e_campo()
    {
        var primeiro = Valido();
        (await _api.Http().PostAsJsonAsync(Rota, primeiro)).StatusCode.Should().Be(HttpStatusCode.Created);

        var mesmoEmail = Valido();
        mesmoEmail["login"] = ((string)primeiro["login"]!).ToUpperInvariant();
        var r = await Enviar(mesmoEmail);
        r.Status.Should().Be(HttpStatusCode.Conflict, r.Bruto);
        (r.Codigo, r.Motivo, r.Campo).Should().Be(("LoginEmUso", "Esse e-mail já está em uso", "login"));

        var mesmoCpf = Valido();
        mesmoCpf["cpf"] = primeiro["cpf"];
        r = await Enviar(mesmoCpf);
        r.Status.Should().Be(HttpStatusCode.Conflict, r.Bruto);
        (r.Codigo, r.Motivo, r.Campo).Should().Be(("CpfEmUso", "Já existe uma conta com esse CPF", "cpf"));
    }

    [Theory]
    [InlineData("102020-01-01")]
    [InlineData("31/12/1990")]
    [InlineData("1990-02-30")]
    public async Task Data_que_nem_converte_vira_400_RequisicaoInvalida_no_campo_e_nao_corpo_vazio(string data)
    {
        var r = await Enviar(Com("dataNascimento", data));

        r.Status.Should().Be(HttpStatusCode.BadRequest, r.Bruto);
        (r.Codigo, r.Motivo, r.Campo).Should().Be(("RequisicaoInvalida", "Data de nascimento inválida", "dataNascimento"));
    }

    [Fact]
    public async Task JSON_malformado_vira_400_RequisicaoInvalida_generico()
    {
        var r = await Enviar(new StringContent("{\"login\": ", Encoding.UTF8, "application/json"));

        r.Status.Should().Be(HttpStatusCode.BadRequest, r.Bruto);
        r.Codigo.Should().Be("RequisicaoInvalida");
        r.Motivo.Should().Be("Dados inválidos: confira os campos e tente de novo.");
    }

    [Fact]
    public async Task Outros_modulos_tambem_mandam_codigo_estavel()
    {
        var cliente = await _api.NovoClienteAsync();

        // 404 do Orquestrador
        var r = await _api.Http(cliente.Token).GetAsync($"/api/bilhetes/{Guid.NewGuid()}/cashout");
        r.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var corpo = await ApiFixture.LerAsync(r);
        corpo.GetProperty("codigo").GetString().Should().Be("NaoEncontrado");
        corpo.GetProperty("motivo").GetString().Should().Be("bilhete não encontrado");

        // 400 de regra de entrada (Carteira): codigo padrao RequisicaoInvalida
        r = await _api.Http(_api.TokenGerente).PostAsJsonAsync("/api/carteira/creditos", new { clienteId = cliente.ClienteId, valor = -1 });
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        corpo = await ApiFixture.LerAsync(r);
        corpo.GetProperty("codigo").GetString().Should().Be("RequisicaoInvalida");
        corpo.GetProperty("motivo").GetString().Should().NotBeNullOrWhiteSpace();

        // Query que nao converte (de=abc): 400 com corpo, nao vazio
        r = await _api.Http(cliente.Token).GetAsync("/api/bilhetes?de=abc");
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ApiFixture.LerAsync(r)).GetProperty("codigo").GetString().Should().Be("RequisicaoInvalida");
    }
}
