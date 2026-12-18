using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Identidade;

/// <summary>Redefinicao de senha (secao "RedefinicaoSenha").</summary>
public sealed class OpcoesRedefinicaoSenha
{
    public const string Secao = "RedefinicaoSenha";

    /// <summary>Validade do link, em minutos (limitada a 5..60).</summary>
    public int ValidadeMinutos { get; set; } = 60;

    internal TimeSpan Validade => TimeSpan.FromMinutes(Math.Clamp(ValidadeMinutos, 5, 60));
}

public enum FalhaRedefinicaoSenha
{
    DadosInvalidos,
    TokenInvalido,
    TokenExpirado,
}

public sealed record ResultadoRedefinicaoSenha(FalhaRedefinicaoSenha? Falha, string? Mensagem, string? Campo)
{
    public bool Sucesso => Falha is null;

    internal static readonly ResultadoRedefinicaoSenha Ok = new(null, null, null);

    internal static ResultadoRedefinicaoSenha Recusado(FalhaRedefinicaoSenha f, string mensagem, string? campo)
        => new(f, mensagem, campo);
}

/// <summary>
/// "Esqueci minha senha": Solicitar gera um token de uso unico (so o hash no banco) e enfileira o e-mail com o
/// link; Redefinir confere o token e troca a senha. Nunca revela se o e-mail tem conta: Solicitar se comporta igual
/// para os dois casos (o e-mail sai em segundo plano, pela FilaEmail).
/// </summary>
public sealed class RedefinicaoSenhaService
{
    public const string CampoToken = "token";
    public const string CampoNovaSenha = "novaSenha";

    public const string MensagemTokenInvalido = "Este link de redefinição não é válido ou já foi usado. Peça um novo.";
    public const string MensagemTokenExpirado = "Este link de redefinição expirou. Peça um novo.";

    private readonly IdentidadeDbContext _db;
    private readonly IPasswordHasher<Usuario> _hasher;
    private readonly FilaEmail _fila;
    private readonly IOptionsMonitor<OpcoesEmail> _email;
    private readonly IOptionsMonitor<OpcoesRedefinicaoSenha> _opcoes;
    private readonly TimeProvider _relogio;
    private readonly ILogger<RedefinicaoSenhaService> _log;
    private readonly CarimboCredencial? _carimbos;

    public RedefinicaoSenhaService(
        IdentidadeDbContext db,
        IPasswordHasher<Usuario> hasher,
        FilaEmail fila,
        IOptionsMonitor<OpcoesEmail> email,
        IOptionsMonitor<OpcoesRedefinicaoSenha> opcoes,
        TimeProvider relogio,
        ILogger<RedefinicaoSenhaService> log,
        CarimboCredencial? carimbos = null)
    {
        _carimbos = carimbos;
        _db = db;
        _hasher = hasher;
        _fila = fila;
        _email = email;
        _opcoes = opcoes;
        _relogio = relogio;
        _log = log;
    }

    /// <summary>
    /// Pedido de redefinicao. E-mail sem conta (ou vazio): nao faz nada. Com conta: invalida os tokens abertos dele,
    /// grava um novo e enfileira o e-mail. O chamador responde sempre a mesma coisa.
    /// </summary>
    public void Solicitar(string? email)
    {
        var login = Usuario.NormalizarLogin(email ?? "");
        if (login.Length is 0 or > 254)
            return;
        var usuario = _db.Usuarios.SingleOrDefault(u => u.Login == login);
        if (usuario is null)
            return;

        var agora = _relogio.GetUtcNow();
        // So o link mais recente vale: pedir de novo invalida os anteriores.
        foreach (var aberto in _db.TokensRedefinicaoSenha.Where(t => t.UsuarioId == usuario.Id && t.UsadoEm == null).ToList())
            aberto.MarcarUsado(agora);

        var validade = _opcoes.CurrentValue.Validade;
        var (emClaro, entidade) = TokenRedefinicaoSenha.Gerar(usuario.Id, agora, validade);
        _db.TokensRedefinicaoSenha.Add(entidade);
        _db.SaveChanges();

        _fila.Enfileirar(MontarEmail(usuario.Login, Link(emClaro), validade));
        _log.LogInformation("Redefinicao de senha pedida para o usuario {UsuarioId}", usuario.Id);
    }

    /// <summary>Troca a senha com um token valido (existe, nao usado, nao expirado) e o invalida.</summary>
    public ResultadoRedefinicaoSenha Redefinir(string? token, string? novaSenha)
    {
        if (string.IsNullOrEmpty(novaSenha) || novaSenha.Length < CadastroService.TamanhoMinimoSenha)
            return ResultadoRedefinicaoSenha.Recusado(FalhaRedefinicaoSenha.DadosInvalidos, MensagensCadastro.SenhaCurta, CampoNovaSenha);

        var hash = TokenRedefinicaoSenha.HashDe(token);
        var registro = hash is null ? null : _db.TokensRedefinicaoSenha.SingleOrDefault(t => t.TokenHash == hash);
        if (registro is null || registro.UsadoEm is not null)
            return ResultadoRedefinicaoSenha.Recusado(FalhaRedefinicaoSenha.TokenInvalido, MensagemTokenInvalido, CampoToken);

        var agora = _relogio.GetUtcNow();
        if (registro.Expirado(agora))
            return ResultadoRedefinicaoSenha.Recusado(FalhaRedefinicaoSenha.TokenExpirado, MensagemTokenExpirado, CampoToken);

        var usuario = _db.Usuarios.SingleOrDefault(u => u.Id == registro.UsuarioId);
        if (usuario is null)
            return ResultadoRedefinicaoSenha.Recusado(FalhaRedefinicaoSenha.TokenInvalido, MensagemTokenInvalido, CampoToken);

        usuario.RedefinirSenha(_hasher.HashPassword(usuario, novaSenha));
        // Usa este e invalida qualquer outro aberto do mesmo usuario.
        foreach (var t in _db.TokensRedefinicaoSenha.Where(t => t.UsuarioId == usuario.Id && t.UsadoEm == null).ToList())
            t.MarcarUsado(agora);
        registro.MarcarUsado(agora);
        _db.SaveChanges();
        // Tokens emitidos antes do reset param de valer ja na proxima requisicao.
        _carimbos?.Atualizar(usuario.Id, usuario.VersaoCredencial);

        _log.LogInformation("Senha redefinida pelo link de e-mail para o usuario {UsuarioId}", usuario.Id);
        return ResultadoRedefinicaoSenha.Ok;
    }

    private string Link(string token)
    {
        var baseFront = _email.CurrentValue.BaseUrlFront.TrimEnd('/');
        return $"{baseFront}/redefinir-senha?token={Uri.EscapeDataString(token)}";
    }

    internal static MensagemEmail MontarEmail(string para, string link, TimeSpan validade)
    {
        var minutos = (int)validade.TotalMinutes;
        var linkHtml = WebUtility.HtmlEncode(link);
        const string assunto = "Redefinição de senha - Dupla Chance";
        var html = $"""
            <p>Olá!</p>
            <p>Recebemos um pedido para redefinir a senha da sua conta na Dupla Chance.</p>
            <p><a href="{linkHtml}">Clique aqui para criar uma nova senha</a></p>
            <p>Ou copie e cole no navegador: {linkHtml}</p>
            <p>O link vale por {minutos} minutos e só pode ser usado uma vez.</p>
            <p>Se você não pediu, ignore este e-mail: sua senha continua a mesma.</p>
            """;
        var texto = $"""
            Recebemos um pedido para redefinir a senha da sua conta na Dupla Chance.
            Crie uma nova senha em: {link}
            O link vale por {minutos} minutos e só pode ser usado uma vez.
            Se você não pediu, ignore este e-mail: sua senha continua a mesma.
            """;
        return new MensagemEmail(para, assunto, html, texto);
    }
}
