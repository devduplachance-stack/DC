using System.Globalization;
using System.Net;
using System.Text;
using DuplaChance.Auditoria;
using DuplaChance.Carteira;
using DuplaChance.Identidade;
using DuplaChance.Orquestrador;
using DuplaChance.Seguranca;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DuplaChance.Api;

/// <summary>
/// Relatorio semanal por e-mail (secao "RelatorioSemanal"), so numeros agregados da operacao. Tambem mantem a chave
/// do Brevo em uso (o keep-alive GET /v3/account continua como reserva). Tudo por configuracao/variavel de ambiente:
/// RelatorioSemanal__Habilitado, RelatorioSemanal__Destinatarios ("a@x.com,b@y.com"), RelatorioSemanal__DiaSemana,
/// RelatorioSemanal__Hora.
/// </summary>
public sealed class OpcoesRelatorioSemanal
{
    public const string Secao = "RelatorioSemanal";

    /// <summary>Desligado por padrao: so envia quando ligado E com destinatario.</summary>
    public bool Habilitado { get; set; }

    /// <summary>E-mails separados por virgula ou ponto e virgula.</summary>
    public string Destinatarios { get; set; } = "";

    /// <summary>Dia do envio (horario de Brasilia). Padrao: segunda.</summary>
    public DayOfWeek DiaSemana { get; set; } = DayOfWeek.Monday;

    /// <summary>Hora do envio (0-23, horario de Brasilia). Padrao: 8h.</summary>
    public int Hora { get; set; } = 8;

    /// <summary>Quantas ligas/jogos no ranking por volume.</summary>
    public int Top { get; set; } = 5;

    public IReadOnlyList<string> ListaDestinatarios() => Destinatarios
        .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(e => e.Contains('@'))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
}

public sealed record ItemVolume(string Nome, int Apostas, decimal Volume);

/// <summary>Numeros da semana [Inicio, Fim). Nada de cliente identificado: so contagens e somas.</summary>
public sealed record RelatorioSemanalDados(
    DateTimeOffset Inicio,
    DateTimeOffset Fim,
    int Apostas,
    decimal Volume,
    int BilhetesLiquidados,
    decimal StakeLiquidado,
    decimal RetornoPago,
    decimal ResultadoCasa,
    decimal? MargemRealizada,
    int ClientesAtivos,
    int NovosCadastros,
    int Cashouts,
    decimal ValorCashouts,
    int Pagamentos,
    decimal ValorPagamentos,
    IReadOnlyList<ItemVolume> TopLigas,
    IReadOnlyList<ItemVolume> TopJogos,
    int BilhetesAbertos,
    decimal StakeAberto,
    decimal PremioPotencialAberto);

/// <summary>Calendario do relatorio: a semana fechada mais recente termina no ultimo horario de envio.</summary>
public static class AgendaRelatorioSemanal
{
    // Horario de Brasilia (UTC-3, sem horario de verao desde 2019), como o fechamento semanal.
    internal static readonly TimeSpan OffsetBrasilia = TimeSpan.FromHours(-3);

    /// <summary>Ultimo horario de envio (dia/hora configurados) ate "agora", inclusive.</summary>
    public static DateTimeOffset UltimoEnvio(DateTimeOffset agora, OpcoesRelatorioSemanal opcoes)
    {
        var local = agora.ToOffset(OffsetBrasilia);
        var hora = Math.Clamp(opcoes.Hora, 0, 23);
        var dias = ((int)local.DayOfWeek - (int)opcoes.DiaSemana + 7) % 7;
        var envio = new DateTimeOffset(local.Date.AddDays(-dias).AddHours(hora), OffsetBrasilia);
        return envio > local ? envio.AddDays(-7) : envio;
    }

    /// <summary>Semana coberta pelo envio mais recente: os 7 dias antes dele.</summary>
    public static (DateTimeOffset Inicio, DateTimeOffset Fim) Periodo(DateTimeOffset agora, OpcoesRelatorioSemanal opcoes)
    {
        var fim = UltimoEnvio(agora, opcoes);
        return (fim.AddDays(-7), fim);
    }
}

/// <summary>Junta os numeros da semana dos modulos (leitura apenas).</summary>
public sealed class MontadorRelatorioSemanal
{
    private readonly OrquestradorDbContext _bilhetes;
    private readonly CarteiraDbContext _carteira;
    private readonly IdentidadeDbContext _identidade;

    public MontadorRelatorioSemanal(OrquestradorDbContext bilhetes, CarteiraDbContext carteira, IdentidadeDbContext identidade)
    {
        _bilhetes = bilhetes;
        _carteira = carteira;
        _identidade = identidade;
    }

    public RelatorioSemanalDados Montar(DateTimeOffset inicio, DateTimeOffset fim, int top = 5)
    {
        var ini = inicio.ToUniversalTime();
        var ate = fim.ToUniversalTime();

        var feitas = _bilhetes.Bilhetes.AsNoTracking()
            .Where(b => b.CriadoEm >= ini && b.CriadoEm < ate)
            .Select(b => new
            {
                b.ClientId,
                b.Valor,
                Pernas = b.Selecoes.Select(s => new { s.FixtureId, s.Competicao, s.Mandante, s.Visitante }).ToList(),
            })
            .ToList();

        var liquidados = _bilhetes.Bilhetes.AsNoTracking()
            .Where(b => b.Status != StatusBilhete.Aberto && b.LiquidadoEm >= ini && b.LiquidadoEm < ate)
            .Select(b => new { b.Status, b.Valor, b.ValorPago, b.PremioPotencial })
            .ToList();

        var abertos = ExposicaoAberta.Totais(_bilhetes);

        var novos = _identidade.Usuarios.AsNoTracking()
            .Count(u => u.Perfil == Perfil.Cliente && u.CriadoEm >= ini && u.CriadoEm < ate);

        var pagamentos = _carteira.Fechamentos.AsNoTracking()
            .Where(f => f.Corte >= ini && f.Corte < ate && f.APagar > 0m)
            .Select(f => f.APagar)
            .ToList();

        var stakeLiquidado = liquidados.Sum(b => b.Valor);
        var retorno = liquidados.Sum(b => ResultadoFinanceiro.Retorno(b.Status, b.ValorPago, b.PremioPotencial));
        var resultadoCasa = ResultadoFinanceiro.Casa(stakeLiquidado, retorno);
        var cashouts = liquidados.Where(b => b.Status == StatusBilhete.Cashout).ToList();

        // Volume por liga/jogo: o stake de um bilhete se divide igualmente entre as pernas (multipla nao conta em dobro).
        var pernas = feitas
            .SelectMany(b => b.Pernas.Select(p => (Perna: p, Parte: b.Pernas.Count == 0 ? 0m : b.Valor / b.Pernas.Count)))
            .ToList();
        var topLigas = pernas
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Perna.Competicao) ? "Sem liga" : x.Perna.Competicao!)
            .Select(g => new ItemVolume(g.Key, g.Count(), Math.Round(g.Sum(x => x.Parte), 2)))
            .OrderByDescending(i => i.Volume).ThenBy(i => i.Nome, StringComparer.Ordinal)
            .Take(top).ToList();
        var topJogos = pernas
            .GroupBy(x => x.Perna.FixtureId)
            .Select(g =>
            {
                var p = g.First().Perna;
                var nome = p.Mandante is { Length: > 0 } && p.Visitante is { Length: > 0 } ? $"{p.Mandante} x {p.Visitante}" : g.Key;
                return new ItemVolume(nome, g.Count(), Math.Round(g.Sum(x => x.Parte), 2));
            })
            .OrderByDescending(i => i.Volume).ThenBy(i => i.Nome, StringComparer.Ordinal)
            .Take(top).ToList();

        return new RelatorioSemanalDados(
            inicio, fim,
            Apostas: feitas.Count,
            Volume: feitas.Sum(b => b.Valor),
            BilhetesLiquidados: liquidados.Count,
            StakeLiquidado: stakeLiquidado,
            RetornoPago: retorno,
            ResultadoCasa: resultadoCasa,
            MargemRealizada: stakeLiquidado > 0m ? Math.Round(resultadoCasa / stakeLiquidado, 4) : null,
            ClientesAtivos: feitas.Select(b => b.ClientId).Distinct().Count(),
            NovosCadastros: novos,
            Cashouts: cashouts.Count,
            ValorCashouts: cashouts.Sum(b => b.ValorPago ?? 0m),
            Pagamentos: pagamentos.Count,
            ValorPagamentos: pagamentos.Sum(),
            TopLigas: topLigas,
            TopJogos: topJogos,
            BilhetesAbertos: abertos.Bilhetes,
            StakeAberto: abertos.Stake,
            PremioPotencialAberto: abertos.PremioPotencial);
    }
}

/// <summary>Texto e HTML do e-mail. So numeros agregados e nomes de liga/jogo: nenhum dado de cliente.</summary>
public static class EmailRelatorioSemanal
{
    // A API roda com InvariantGlobalization (sem a cultura pt-BR): o formato brasileiro e montado aqui.
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>"1,234.50" (invariante) vira "1.234,50".</summary>
    private static string Br(string invariante) => invariante.Replace(",", "\u0001").Replace(".", ",").Replace("\u0001", ".");
    public static string Inteiro(int v) => Br(v.ToString("N0", Inv));
    public static string Reais(decimal v) => (v < 0 ? "-R$ " : "R$ ") + Br(Math.Abs(v).ToString("N2", Inv));
    public static string Pct(decimal? v) => v is { } x ? Br((x * 100m).ToString("0.0", Inv)) + "%" : "–";
    private static string Data(DateTimeOffset d) => d.ToOffset(AgendaRelatorioSemanal.OffsetBrasilia).ToString("dd/MM/yyyy HH:mm", Inv);

    public static string Assunto(RelatorioSemanalDados r)
        => $"Dupla Chance — relatório semanal {r.Inicio.ToOffset(AgendaRelatorioSemanal.OffsetBrasilia):dd/MM} a {r.Fim.ToOffset(AgendaRelatorioSemanal.OffsetBrasilia).AddMinutes(-1):dd/MM}";

    public static IReadOnlyList<(string Rotulo, string Valor)> Linhas(RelatorioSemanalDados r) =>
    [
        ("Período", $"{Data(r.Inicio)} a {Data(r.Fim)} (horário de Brasília)"),
        ("Apostas", Inteiro(r.Apostas)),
        ("Volume apostado", Reais(r.Volume)),
        ("Bilhetes liquidados", Inteiro(r.BilhetesLiquidados)),
        ("Stake liquidado", Reais(r.StakeLiquidado)),
        ("Retorno pago", Reais(r.RetornoPago)),
        ("Resultado da casa (GGR)", Reais(r.ResultadoCasa)),
        ("Margem realizada", Pct(r.MargemRealizada)),
        ("Clientes ativos", Inteiro(r.ClientesAtivos)),
        ("Novos cadastros", Inteiro(r.NovosCadastros)),
        ("Cashouts", $"{Inteiro(r.Cashouts)} ({Reais(r.ValorCashouts)})"),
        ("Pagamentos do fechamento (Pix)", $"{Inteiro(r.Pagamentos)} ({Reais(r.ValorPagamentos)})"),
        ("Exposição aberta agora", $"{Inteiro(r.BilhetesAbertos)} bilhete(s), stake {Reais(r.StakeAberto)}, prêmio potencial {Reais(r.PremioPotencialAberto)}"),
    ];

    public static MensagemEmail Montar(string para, RelatorioSemanalDados r)
    {
        var linhas = Linhas(r);
        var texto = new StringBuilder();
        texto.AppendLine(Assunto(r)).AppendLine();
        foreach (var (rotulo, valor) in linhas)
            texto.AppendLine($"{rotulo}: {valor}");
        AnexarTexto(texto, "Ligas com mais volume", r.TopLigas);
        AnexarTexto(texto, "Jogos com mais volume", r.TopJogos);

        var html = new StringBuilder();
        html.Append("<div style=\"font-family:Arial,sans-serif;font-size:14px;color:#111\">");
        html.Append($"<h2 style=\"margin:0 0 12px\">{H(Assunto(r))}</h2>");
        html.Append("<table cellpadding=\"6\" style=\"border-collapse:collapse\">");
        foreach (var (rotulo, valor) in linhas)
            html.Append($"<tr><td style=\"color:#555\">{H(rotulo)}</td><td><b>{H(valor)}</b></td></tr>");
        html.Append("</table>");
        AnexarHtml(html, "Ligas com mais volume", r.TopLigas);
        AnexarHtml(html, "Jogos com mais volume", r.TopJogos);
        html.Append("<p style=\"color:#888;font-size:12px\">Mensagem automática. Números agregados, sem dados de clientes.</p></div>");

        return new MensagemEmail(para, Assunto(r), html.ToString(), texto.ToString());
    }

    private static string H(string s) => WebUtility.HtmlEncode(s);

    private static void AnexarTexto(StringBuilder sb, string titulo, IReadOnlyList<ItemVolume> itens)
    {
        sb.AppendLine().AppendLine(titulo + ":");
        if (itens.Count == 0) sb.AppendLine("- sem apostas no período");
        foreach (var i in itens)
            sb.AppendLine($"- {i.Nome}: {Reais(i.Volume)} ({i.Apostas} seleções)");
    }

    private static void AnexarHtml(StringBuilder sb, string titulo, IReadOnlyList<ItemVolume> itens)
    {
        sb.Append($"<h3 style=\"margin:16px 0 6px\">{H(titulo)}</h3>");
        if (itens.Count == 0) { sb.Append("<p>Sem apostas no período.</p>"); return; }
        sb.Append("<ol>");
        foreach (var i in itens)
            sb.Append($"<li>{H(i.Nome)}: <b>{H(Reais(i.Volume))}</b> ({i.Apostas} seleções)</li>");
        sb.Append("</ol>");
    }
}

/// <summary>
/// Decide e faz o envio da semana. Idempotente entre reinicios: cada envio grava RelatorioSemanalEnviado na
/// auditoria (ator Sistema) e uma semana com esse registro nao e enviada de novo. Falha do Brevo: loga, tenta de novo
/// no proximo ciclo (ate <see cref="MaxTentativas"/> por semana) e nunca derruba a API.
/// </summary>
public sealed class ServicoRelatorioSemanal
{
    public const int MaxTentativas = 3;

    private readonly IServiceScopeFactory _escopos;
    private readonly IEnvioEmail _envio;
    private readonly IOptionsMonitor<OpcoesRelatorioSemanal> _opcoes;
    private readonly ILogger<ServicoRelatorioSemanal> _log;
    private readonly object _trava = new();
    private DateTimeOffset _semanaTentada;
    private int _tentativas;

    public ServicoRelatorioSemanal(
        IServiceScopeFactory escopos, IEnvioEmail envio, IOptionsMonitor<OpcoesRelatorioSemanal> opcoes,
        ILogger<ServicoRelatorioSemanal> log)
    {
        _escopos = escopos;
        _envio = envio;
        _opcoes = opcoes;
        _log = log;
    }

    public enum Desfecho { Desligado, SemDestinatario, JaEnviado, Enviado, Falhou, Desistiu }

    public async Task<Desfecho> EnviarSeDevidoAsync(DateTimeOffset agora, CancellationToken ct)
    {
        var opcoes = _opcoes.CurrentValue;
        if (!opcoes.Habilitado) return Desfecho.Desligado;
        var destinatarios = opcoes.ListaDestinatarios();
        if (destinatarios.Count == 0) return Desfecho.SemDestinatario;

        var (inicio, fim) = AgendaRelatorioSemanal.Periodo(agora, opcoes);
        using var escopo = _escopos.CreateScope();
        var sp = escopo.ServiceProvider;
        var auditoria = sp.GetRequiredService<AuditoriaDbContext>();
        var fimUtc = fim.ToUniversalTime();
        if (auditoria.Registros.AsNoTracking().Any(r => r.Acao == AcaoAuditoria.RelatorioSemanalEnviado && r.Em >= fimUtc))
            return Desfecho.JaEnviado;

        lock (_trava)
        {
            if (_semanaTentada != fim) { _semanaTentada = fim; _tentativas = 0; }
            if (_tentativas >= MaxTentativas) return Desfecho.Desistiu;
            _tentativas++;
        }

        var dados = sp.GetRequiredService<MontadorRelatorioSemanal>().Montar(inicio, fim, Math.Clamp(opcoes.Top, 1, 20));
        var enviados = 0;
        foreach (var para in destinatarios)
        {
            if (await _envio.EnviarAsync(EmailRelatorioSemanal.Montar(para, dados), ct))
                enviados++;
        }

        if (enviados == 0)
        {
            _log.LogError("Relatorio semanal de {Inicio:yyyy-MM-dd} a {Fim:yyyy-MM-dd} nao foi enviado (tentativa {N} de {Max})",
                inicio, fim, _tentativas, MaxTentativas);
            return Desfecho.Falhou;
        }

        sp.GetRequiredService<IRegistroAuditoria>().Registrar(new EventoAuditoria(
            AcaoAuditoria.RelatorioSemanalEnviado, Ator.Sistema, null, null,
            new Dictionary<string, string?>
            {
                ["inicio"] = inicio.ToString("O", CultureInfo.InvariantCulture),
                ["fim"] = fim.ToString("O", CultureInfo.InvariantCulture),
                ["destinatarios"] = enviados.ToString(CultureInfo.InvariantCulture),
            },
            agora));
        _log.LogInformation("Relatorio semanal de {Inicio:yyyy-MM-dd} a {Fim:yyyy-MM-dd} enviado para {N} destinatario(s)",
            inicio, fim, enviados);
        return Desfecho.Enviado;
    }
}

/// <summary>
/// Timer do relatorio: confere de hora em hora se a semana ja pode ser enviada. Nao segura a subida da API (o
/// primeiro ciclo roda depois do start) e nenhum erro dele derruba o processo.
/// </summary>
public sealed class RelatorioSemanalAgendado : BackgroundService
{
    public static readonly TimeSpan Intervalo = TimeSpan.FromHours(1);

    private readonly ServicoRelatorioSemanal _servico;
    private readonly TimeProvider _relogio;
    private readonly IOptionsMonitor<OpcoesRelatorioSemanal> _opcoes;
    private readonly ILogger<RelatorioSemanalAgendado> _log;

    public RelatorioSemanalAgendado(
        ServicoRelatorioSemanal servico, TimeProvider relogio, IOptionsMonitor<OpcoesRelatorioSemanal> opcoes,
        ILogger<RelatorioSemanalAgendado> log)
    {
        _servico = servico;
        _relogio = relogio;
        _opcoes = opcoes;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        if (!_opcoes.CurrentValue.Habilitado)
            _log.LogInformation("Relatorio semanal desligado (RelatorioSemanal:Habilitado = false)");
        try
        {
            // Espera curta antes do 1o ciclo: a API termina de subir (migracoes, aquecimento) antes.
            await Task.Delay(TimeSpan.FromMinutes(1), _relogio, ct);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await _servico.EnviarSeDevidoAsync(_relogio.GetUtcNow(), ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    _log.LogError("Relatorio semanal: erro inesperado ({Tipo}): {Erro}", e.GetType().Name, e.Message);
                }
                await Task.Delay(Intervalo, _relogio, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // desligando
        }
    }
}

public static class RelatorioSemanalRegistro
{
    public static IServiceCollection AddRelatorioSemanal(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<OpcoesRelatorioSemanal>(config.GetSection(OpcoesRelatorioSemanal.Secao));
        services.AddScoped<MontadorRelatorioSemanal>();
        services.AddSingleton<ServicoRelatorioSemanal>();
        services.AddHostedService<RelatorioSemanalAgendado>();
        return services;
    }
}
