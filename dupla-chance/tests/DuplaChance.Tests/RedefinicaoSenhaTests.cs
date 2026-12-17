using System.Net;
using System.Text.Json;
using DuplaChance.Identidade;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DuplaChance.Tests;

// Esqueci minha senha: token de uso unico (so o hash no banco), validade, troca da senha, e-mail pelo Brevo
// (com fallback de log sem chave) e o keep-alive da chave.
public sealed class RedefinicaoSenhaTests : IDisposable
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 17, 15, 0, 0, TimeSpan.Zero);
    private const string Email = "maria@exemplo.com";
    private const string SenhaAntiga = "senha-antiga-123";

    private readonly IdentidadeDbTeste _banco = new();
    private readonly RelogioFixo _relogio = new(Agora);
    private readonly FilaEmail _fila = new();
    private readonly PasswordHasher<Usuario> _hasher = new();

    public RedefinicaoSenhaTests()
    {
        var r = new CadastroService(_banco.Db).CadastrarCliente(
            new DadosCadastroCliente(Email, SenhaAntiga, "Maria Silva", "529.982.247-25", new DateOnly(1990, 5, 10), Email, true,
                ContatoTeste.Celular, ContatoTeste.Endereco), Agora);
        r.Sucesso.Should().BeTrue();
    }

    public void Dispose() => _banco.Dispose();

    private RedefinicaoSenhaService Servico(int validadeMinutos = 60) => new(
        _banco.NovoContexto(), _hasher, _fila,
        new MonitorFixo<OpcoesEmail>(new OpcoesEmail { BaseUrlFront = "https://front.teste/" }),
        new MonitorFixo<OpcoesRedefinicaoSenha>(new OpcoesRedefinicaoSenha { ValidadeMinutos = validadeMinutos }),
        _relogio, NullLogger<RedefinicaoSenhaService>.Instance);

    private List<MensagemEmail> EmailsNaFila()
    {
        var lista = new List<MensagemEmail>();
        while (_fila.Leitor.TryRead(out var m)) lista.Add(m);
        return lista;
    }

    /// <summary>Pede a redefinicao e devolve o token em claro, tirado do link do e-mail enfileirado.</summary>
    private string PedirToken(string email = Email)
    {
        Servico().Solicitar(email);
        var mensagem = EmailsNaFila().Should().ContainSingle().Subject;
        return TokenDoLink(mensagem.Texto);
    }

    internal static string TokenDoLink(string texto)
    {
        var inicio = texto.IndexOf("token=", StringComparison.Ordinal) + "token=".Length;
        var fim = inicio;
        while (fim < texto.Length && !char.IsWhiteSpace(texto[fim])) fim++;
        return Uri.UnescapeDataString(texto[inicio..fim]);
    }

    private bool SenhaConfere(string senha)
    {
        using var db = _banco.NovoContexto();
        var u = db.Usuarios.Single(x => x.Login == Email);
        return _hasher.VerifyHashedPassword(u, u.SenhaHash, senha) != PasswordVerificationResult.Failed;
    }

    // --- Solicitar ---

    [Fact]
    public void Email_existente_gera_um_token_com_so_o_hash_no_banco_e_enfileira_o_email_com_o_link()
    {
        Servico().Solicitar("  MARIA@exemplo.com ");

        var mensagem = EmailsNaFila().Should().ContainSingle().Subject;
        mensagem.Para.Should().Be(Email);
        mensagem.Texto.Should().Contain("https://front.teste/redefinir-senha?token=");
        mensagem.Html.Should().Contain("https://front.teste/redefinir-senha?token=");
        var token = TokenDoLink(mensagem.Texto);
        token.Length.Should().BeGreaterThanOrEqualTo(43, "256 bits em base64url");

        using var db = _banco.NovoContexto();
        var registro = db.TokensRedefinicaoSenha.Should().ContainSingle().Subject;
        registro.TokenHash.Should().HaveLength(64).And.NotContain(token);
        registro.TokenHash.Should().Be(TokenRedefinicaoSenha.HashDe(token));
        registro.ExpiraEm.Should().Be(Agora.AddMinutes(60));
        registro.UsadoEm.Should().BeNull();
    }

    [Theory]
    [InlineData("ninguem@exemplo.com")]
    [InlineData("")]
    [InlineData(null)]
    public void Email_sem_conta_nao_cria_token_nem_email(string? email)
    {
        Servico().Solicitar(email);

        EmailsNaFila().Should().BeEmpty();
        using var db = _banco.NovoContexto();
        db.TokensRedefinicaoSenha.Should().BeEmpty();
    }

    [Fact]
    public void Validade_fica_entre_5_e_60_minutos()
    {
        Servico(validadeMinutos: 600).Solicitar(Email);
        Servico(validadeMinutos: 30).Solicitar(Email);

        using var db = _banco.NovoContexto();
        db.TokensRedefinicaoSenha.OrderBy(t => t.ExpiraEm).Select(t => t.ExpiraEm).ToList()
            .Should().Equal(Agora.AddMinutes(30), Agora.AddMinutes(60));
    }

    [Fact]
    public void Pedir_de_novo_invalida_o_link_anterior()
    {
        var primeiro = PedirToken();
        var segundo = PedirToken();

        Servico().Redefinir(primeiro, "nova-senha-123").Falha.Should().Be(FalhaRedefinicaoSenha.TokenInvalido);
        Servico().Redefinir(segundo, "nova-senha-123").Sucesso.Should().BeTrue();
    }

    // --- Redefinir ---

    [Fact]
    public void Token_valido_troca_a_senha_e_nao_vale_uma_segunda_vez()
    {
        var token = PedirToken();

        Servico().Redefinir(token, "nova-senha-123").Sucesso.Should().BeTrue();

        SenhaConfere("nova-senha-123").Should().BeTrue();
        SenhaConfere(SenhaAntiga).Should().BeFalse();
        using (var db = _banco.NovoContexto())
            db.TokensRedefinicaoSenha.Single().UsadoEm.Should().Be(Agora);

        var deNovo = Servico().Redefinir(token, "outra-senha-456");
        deNovo.Falha.Should().Be(FalhaRedefinicaoSenha.TokenInvalido);
        deNovo.Campo.Should().Be("token");
        SenhaConfere("nova-senha-123").Should().BeTrue("o segundo uso nao troca nada");
    }

    [Fact]
    public void Token_expirado_e_recusado_com_TokenExpirado()
    {
        var token = PedirToken();
        _relogio.Agora = Agora.AddMinutes(60);

        var r = Servico().Redefinir(token, "nova-senha-123");

        r.Falha.Should().Be(FalhaRedefinicaoSenha.TokenExpirado);
        r.Mensagem.Should().Be(RedefinicaoSenhaService.MensagemTokenExpirado);
        r.Campo.Should().Be("token");
        SenhaConfere(SenhaAntiga).Should().BeTrue();
    }

    [Fact]
    public void Um_minuto_antes_de_expirar_ainda_vale()
    {
        var token = PedirToken();
        _relogio.Agora = Agora.AddMinutes(59);

        Servico().Redefinir(token, "nova-senha-123").Sucesso.Should().BeTrue();
    }

    [Theory]
    [InlineData("token-que-nao-existe")]
    [InlineData("")]
    [InlineData(null)]
    public void Token_desconhecido_e_recusado_com_TokenInvalido(string? token)
    {
        var r = Servico().Redefinir(token, "nova-senha-123");

        r.Falha.Should().Be(FalhaRedefinicaoSenha.TokenInvalido);
        r.Mensagem.Should().Be(RedefinicaoSenhaService.MensagemTokenInvalido);
        r.Campo.Should().Be("token");
    }

    [Theory]
    [InlineData("curta")]
    [InlineData("")]
    [InlineData(null)]
    public void Senha_nova_curta_e_recusada_sem_gastar_o_token(string? senha)
    {
        var token = PedirToken();

        var r = Servico().Redefinir(token, senha);

        r.Falha.Should().Be(FalhaRedefinicaoSenha.DadosInvalidos);
        r.Campo.Should().Be("novaSenha");
        Servico().Redefinir(token, "nova-senha-123").Sucesso.Should().BeTrue("o token segue valido");
    }

    [Fact]
    public void Nova_senha_entra_no_login()
    {
        var token = PedirToken();
        Servico().Redefinir(token, "nova-senha-123");

        var jwt = new OpcoesJwt
        {
            Emissor = "dupla-chance-api", Audiencia = "dupla-chance",
            Chave = "chave-de-teste-com-pelo-menos-32-bytes!!", ValidadeMinutos = 60,
        };
        var autenticacao = new AutenticacaoService(_banco.NovoContexto(), Options.Create(jwt), _relogio);
        autenticacao.Autenticar(Email, "nova-senha-123").Token.Should().NotBeNull();
        autenticacao.Autenticar(Email, SenhaAntiga).Token.Should().BeNull();
    }

    // --- Brevo ---

    private static MensagemEmail Mensagem() => RedefinicaoSenhaService.MontarEmail(
        Email, "https://front.teste/redefinir-senha?token=abc", TimeSpan.FromMinutes(60));

    [Fact]
    public async Task Brevo_envia_POST_smtp_email_com_a_chave_no_header_e_o_corpo_esperado()
    {
        var http = new HttpBrevoFalso(HttpStatusCode.Created);
        var logs = new OddsApiIoTests.LogsFalsos();
        var envio = new BrevoEmail(http, new MonitorFixo<OpcoesEmail>(OpcoesComChave()), new LoggerFactory([logs]).CreateLogger<BrevoEmail>());

        (await envio.EnviarAsync(Mensagem(), default)).Should().BeTrue();

        var pedido = http.Pedidos.Should().ContainSingle().Subject;
        pedido.Metodo.Should().Be(HttpMethod.Post);
        pedido.Url.Should().Be("https://api.brevo.com/v3/smtp/email");
        pedido.ApiKey.Should().Be("chave-secreta-brevo");
        using var corpo = JsonDocument.Parse(pedido.Corpo!);
        var raiz = corpo.RootElement;
        raiz.GetProperty("sender").GetProperty("email").GetString().Should().Be("nao-responda@duplachance.dev");
        raiz.GetProperty("sender").GetProperty("name").GetString().Should().Be("Dupla Chance");
        raiz.GetProperty("to")[0].GetProperty("email").GetString().Should().Be(Email);
        raiz.GetProperty("subject").GetString().Should().Be("Redefinição de senha - Dupla Chance");
        raiz.GetProperty("htmlContent").GetString().Should().Contain("https://front.teste/redefinir-senha?token=abc");

        logs.Mensagens.Should().NotContain(m => m.Contains("chave-secreta-brevo"), "a chave nunca vai para o log");
    }

    [Fact]
    public async Task Brevo_recusando_devolve_false_e_loga_o_status_sem_a_chave()
    {
        var http = new HttpBrevoFalso(HttpStatusCode.Unauthorized);
        var logs = new OddsApiIoTests.LogsFalsos();
        var envio = new BrevoEmail(http, new MonitorFixo<OpcoesEmail>(OpcoesComChave()), new LoggerFactory([logs]).CreateLogger<BrevoEmail>());

        (await envio.EnviarAsync(Mensagem(), default)).Should().BeFalse();

        logs.Entradas.Should().Contain(e => e.Nivel == LogLevel.Error && e.Mensagem.Contains("401"));
        logs.Mensagens.Should().NotContain(m => m.Contains("chave-secreta-brevo"));
    }

    [Fact]
    public async Task Sem_chave_nao_chama_o_Brevo_e_loga_o_link()
    {
        var http = new HttpBrevoFalso(HttpStatusCode.Created);
        var logs = new OddsApiIoTests.LogsFalsos();
        var envio = new BrevoEmail(http, new MonitorFixo<OpcoesEmail>(new OpcoesEmail()), new LoggerFactory([logs]).CreateLogger<BrevoEmail>());

        (await envio.EnviarAsync(Mensagem(), default)).Should().BeFalse();

        http.Pedidos.Should().BeEmpty();
        var log = logs.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Subject;
        log.Mensagem.Should().Contain("https://front.teste/redefinir-senha?token=abc");
        log.Mensagem.Should().Contain("ma***@exemplo.com").And.NotContain(Email, "o e-mail vai mascarado");
    }

    [Fact]
    public async Task Fila_entrega_o_email_ao_envio_em_segundo_plano()
    {
        var envio = new EnvioCapturado();
        using var servico = new EnvioEmailEmSegundoPlano(_fila, envio, NullLogger<EnvioEmailEmSegundoPlano>.Instance);
        await servico.StartAsync(default);

        Servico().Solicitar(Email);

        var limite = DateTime.UtcNow.AddSeconds(5);
        while (envio.Enviados.IsEmpty && DateTime.UtcNow < limite) await Task.Delay(10);
        envio.Enviados.Should().ContainSingle().Which.Para.Should().Be(Email);
        await servico.StopAsync(default);
    }

    // --- keep-alive ---

    [Fact]
    public async Task Keep_alive_com_chave_consulta_v3_account_ao_subir_e_a_cada_N_dias()
    {
        var http = new HttpBrevoFalso(HttpStatusCode.OK);
        var logs = new OddsApiIoTests.LogsFalsos();
        var opcoes = OpcoesComChave();
        opcoes.Brevo.KeepAliveDias = 3;
        using var cancelar = new CancellationTokenSource();
        var esperas = new List<TimeSpan>();
        var keepAlive = new BrevoKeepAlive(http, new MonitorFixo<OpcoesEmail>(opcoes), new LoggerFactory([logs]).CreateLogger<BrevoKeepAlive>())
        {
            Esperar = (t, _) =>
            {
                esperas.Add(t);
                if (http.Pedidos.Count >= 2 && esperas.Count >= 6) cancelar.Cancel();
                return Task.CompletedTask;
            },
        };

        await keepAlive.StartAsync(cancelar.Token);
        await (keepAlive.ExecuteTask ?? Task.CompletedTask);

        http.Pedidos.Should().HaveCount(2, "uma ao subir e outra depois de 3 dias");
        http.Pedidos.Should().AllSatisfy(p =>
        {
            p.Metodo.Should().Be(HttpMethod.Get);
            p.Url.Should().Be("https://api.brevo.com/v3/account");
            p.ApiKey.Should().Be("chave-secreta-brevo");
        });
        esperas.Should().HaveCount(6).And.AllSatisfy(t => t.Should().Be(TimeSpan.FromDays(1)));
        logs.Mensagens.Should().Contain(m => m.Contains("chave ativa"));
        logs.Mensagens.Should().NotContain(m => m.Contains("chave-secreta-brevo"));
    }

    [Fact]
    public async Task Keep_alive_loga_falha_quando_a_chave_e_recusada()
    {
        var http = new HttpBrevoFalso(HttpStatusCode.Unauthorized);
        var logs = new OddsApiIoTests.LogsFalsos();
        var keepAlive = new BrevoKeepAlive(http, new MonitorFixo<OpcoesEmail>(OpcoesComChave()), new LoggerFactory([logs]).CreateLogger<BrevoKeepAlive>());

        (await keepAlive.ConsultarContaAsync(default)).Should().BeFalse();

        logs.Entradas.Should().Contain(e => e.Nivel == LogLevel.Error && e.Mensagem.Contains("401"));
    }

    [Theory]
    [InlineData("", 30)]
    [InlineData("chave-secreta-brevo", 0)]
    public async Task Keep_alive_sem_chave_ou_com_zero_dias_nao_faz_nada(string chave, int dias)
    {
        var http = new HttpBrevoFalso(HttpStatusCode.OK);
        var opcoes = new OpcoesEmail { Brevo = new OpcoesBrevo { ApiKey = chave, KeepAliveDias = dias } };
        var esperou = false;
        var keepAlive = new BrevoKeepAlive(http, new MonitorFixo<OpcoesEmail>(opcoes), NullLogger<BrevoKeepAlive>.Instance)
        {
            Esperar = (_, _) => { esperou = true; return Task.CompletedTask; },
        };

        await keepAlive.StartAsync(default);
        await (keepAlive.ExecuteTask ?? Task.CompletedTask);

        http.Pedidos.Should().BeEmpty();
        esperou.Should().BeFalse();
    }

    [Theory]
    [InlineData("maria.silva@exemplo.com", "ma***@exemplo.com")]
    [InlineData("a@b.com", "a***@b.com")]
    [InlineData("sem-arroba", "***")]
    public void Email_mascarado_no_log(string email, string esperado)
        => BrevoEmail.MascararEmail(email).Should().Be(esperado);

    private static OpcoesEmail OpcoesComChave() => new()
    {
        Remetente = "nao-responda@duplachance.dev",
        NomeRemetente = "Dupla Chance",
        BaseUrlFront = "https://front.teste",
        Brevo = new OpcoesBrevo { ApiKey = "chave-secreta-brevo" },
    };

    private sealed class EnvioCapturado : IEnvioEmail
    {
        public System.Collections.Concurrent.ConcurrentQueue<MensagemEmail> Enviados { get; } = new();

        public Task<bool> EnviarAsync(MensagemEmail mensagem, CancellationToken ct)
        {
            Enviados.Enqueue(mensagem);
            return Task.FromResult(true);
        }
    }

    /// <summary>Brevo falso: responde sempre o status dado e guarda cada pedido (metodo, URL, header api-key, corpo).</summary>
    private sealed class HttpBrevoFalso(HttpStatusCode status) : HttpMessageHandler, IHttpClientFactory
    {
        public sealed record Pedido(HttpMethod Metodo, string Url, string? ApiKey, string? Corpo);

        public List<Pedido> Pedidos { get; } = new();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Pedidos.Add(new Pedido(
                request.Method,
                request.RequestUri!.ToString(),
                request.Headers.TryGetValues("api-key", out var v) ? v.Single() : null,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(status) { Content = new StringContent("{}") };
        }
    }
}

/// <summary>IOptionsMonitor de teste com um valor fixo.</summary>
internal sealed class MonitorFixo<T>(T valor) : IOptionsMonitor<T>
{
    public T CurrentValue => valor;
    public T Get(string? name) => valor;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
