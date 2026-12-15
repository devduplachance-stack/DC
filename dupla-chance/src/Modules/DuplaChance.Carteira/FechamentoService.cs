using System.Globalization;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DuplaChance.Carteira;

/// <summary>
/// O que aconteceu no fechamento de um cliente. Fechou = false quando este corte ja tinha sido
/// fechado antes para o cliente (nada foi gravado de novo).
/// </summary>
public sealed record FechamentoResultado(
    bool Fechou,
    decimal ResultadoSemana,       // RESULTADO DO CLIENTE: retorno - stake dos bilhetes liquidados na semana; negativo = cliente deve
    decimal SomaAbertos,           // stakes dos bilhetes ainda abertos no corte (reservas preservadas)
    decimal SaldoAposCorte,        // saldo do livro-caixa depois da zeragem: -SomaAbertos
    Pendencia? PendenciaCriada,    // so quando o cliente ficou devendo
    decimal APagar,                // o que a casa paga por Pix, fora da plataforma
    EstadoConta NovoEstado)
{
    /// <summary>Resultado da CASA (GGR) na semana deste cliente: o oposto do resultado do cliente.</summary>
    public decimal ResultadoCasa => -ResultadoSemana;
}

/// <summary>
/// Resultado da quitacao de pendencia: estado da conta depois, valor e quantidade quitados, ou o
/// motivo da recusa (Erro preenchido; nada foi gravado).
/// </summary>
public sealed record ResultadoQuitacao(EstadoConta Estado, decimal ValorQuitado, int PendenciasQuitadas, string? Erro)
{
    public bool Sucesso => Erro is null;
    internal static ResultadoQuitacao Recusada(EstadoConta estado, string erro) => new(estado, 0m, 0, erro);
}

/// <summary>
/// Fechamento semanal com carry-forward dos bilhetes abertos, e ciclo da pendencia.
/// Os instantes sempre vem de fora (parametros); o servico nunca le o relogio.
/// </summary>
public sealed class FechamentoService
{
    // Horario de Brasilia (UTC-3, sem horario de verao desde 2019): define a data do fechamento.
    private static readonly TimeSpan OffsetBrasilia = TimeSpan.FromHours(-3);

    /// <summary>
    /// Semana que contem "agora": termina no proximo domingo as 23:59 de Brasilia (o proprio domingo,
    /// se ainda nao deu 23:59) e comeca no domingo anterior, no mesmo horario.
    /// E o calculo que o job agendado de producao usa para o corte semanal.
    /// </summary>
    public static (DateTimeOffset Inicio, DateTimeOffset Corte) SemanaCorrente(DateTimeOffset agora)
    {
        var local = agora.ToOffset(OffsetBrasilia);
        var dias = ((int)DayOfWeek.Sunday - (int)local.DayOfWeek + 7) % 7;
        var corte = new DateTimeOffset(local.Date.AddDays(dias).AddHours(23).AddMinutes(59), OffsetBrasilia);
        if (corte < local)
            corte = corte.AddDays(7);
        return (corte.AddDays(-7), corte);
    }

    /// <summary>Motivo gravado no bloqueio automatico (registro_bloqueio e auditoria).</summary>
    public const string MotivoPendenciaVencida = "pendência vencida";

    private readonly CarteiraDbContext _db;
    private readonly IBilheteConsulta _bilhetes;
    private readonly IRegistroAuditoria? _auditoria;
    private readonly ILogger _log;

    /// <param name="auditoria">
    /// Trilha de auditoria: fechamento e bloqueio por vencimento entram com o ator Sistema. Sem ela
    /// (testes de regra), nada e auditado.
    /// </param>
    public FechamentoService(
        CarteiraDbContext db, IBilheteConsulta bilhetes,
        IRegistroAuditoria? auditoria = null, ILogger<FechamentoService>? log = null)
    {
        _db = db;
        _bilhetes = bilhetes;
        _auditoria = auditoria;
        _log = log ?? NullLogger<FechamentoService>.Instance;
    }

    /// <summary>
    /// Fecha a semana (inicioSemana, corte] do cliente. O resultado vem dos bilhetes liquidados
    /// na janela; o credito nao entra na conta. A zeragem leva o saldo a -somaAbertos, para que
    /// a reserva dos bilhetes ainda abertos atravesse o corte. Tudo e gravado num unico
    /// SaveChanges. Fechar o mesmo corte de novo nao grava nada (nem audita de novo).
    /// </summary>
    /// <param name="auditadoEm">Quando o fechamento rodou, para a auditoria. Padrao: o proprio corte.</param>
    public FechamentoResultado FecharSemana(
        ClientId cliente, DateTimeOffset inicioSemana, DateTimeOffset corte, DateTimeOffset? auditadoEm = null)
    {
        corte = corte.ToUniversalTime();
        var id = cliente.Value;

        // Idempotencia: um FechamentoSemana por (cliente, corte). Se ja existe, nada e gravado e
        // nada e pago de novo.
        var anterior = FechamentoJaFeito(id, corte);
        if (anterior is not null)
            return JaFechado(anterior);

        var conta = ObterOuCriarConta(id, corte);

        // Tudo "como no corte": o resultado nao depende de quando o fechamento roda. Lancamentos
        // feitos depois do corte (credito ou aposta da semana nova) ficam de fora.
        var saldoNoCorte = _db.Lancamentos.Where(x => x.ClientId == id && x.CriadoEm <= corte).Sum(x => x.Valor);
        var somaAbertos = _bilhetes.SomaStakesAbertos(cliente, corte).Amount;
        var resultado = _bilhetes.ResultadoLiquidado(cliente, inicioSemana, corte).Amount;

        Pendencia? pendencia = null;
        var aPagar = 0m;

        if (resultado < 0m)
        {
            // Cliente deve: a divida vai para a Pendencia (72h a partir do corte), fora do livro-caixa.
            pendencia = new Pendencia(id, -resultado, corte);
            _db.Pendencias.Add(pendencia);
            if (conta.Estado == EstadoConta.Ativa)
                conta.MarcarPendente();
        }
        else if (resultado > 0m)
        {
            // Casa deve: paga por Pix o proprio resultado.
            aPagar = resultado;
        }

        // Zeragem: leva o saldo do corte a -somaAbertos. O que sobra negativo e a reserva dos
        // bilhetes abertos; quando eles forem liquidados, o resultado entra na semana da liquidacao.
        // O lancamento e carimbado com o proprio corte, entao pertence a semana que ele fecha.
        var zeragem = -somaAbertos - saldoNoCorte;
        if (zeragem != 0m)
        {
            // Uma zeragem por (cliente, corte), como a marca: o instante inteiro do corte, em UTC, e
            // nao so a data, para dois cortes no mesmo dia nao colidirem.
            var chave = $"zeragem:{id}:{corte.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffffffZ}";
            _db.Lancamentos.Add(new LedgerEntry(id, LedgerType.ZeragemFechamento, zeragem, chave, criadoEm: corte));
        }

        // A marca e gravada sempre, mesmo com zeragem 0 e nada a pagar.
        _db.Fechamentos.Add(new FechamentoSemana(id, corte, resultado, aPagar, somaAbertos));

        try
        {
            _db.SaveChanges();
        }
        catch (DbUpdateException)
        {
            // Corrida: outra execucao fechou este mesmo corte antes. O indice unico rejeitou tudo
            // (o SaveChanges e atomico); descarta o que estava pendente e devolve o que ja valia.
            _db.ChangeTracker.Clear();
            anterior = FechamentoJaFeito(id, corte);
            if (anterior is null)
                throw; // a falha foi outra coisa
            return JaFechado(anterior);
        }

        var fechado = new FechamentoResultado(true, resultado, somaAbertos, -somaAbertos, pendencia, aPagar, conta.Estado);
        AuditarFechamento(id, inicioSemana, corte, fechado, auditadoEm ?? corte);
        return fechado;
    }

    private void AuditarFechamento(
        Guid clientId, DateTimeOffset inicio, DateTimeOffset corte, FechamentoResultado r, DateTimeOffset em)
    {
        var detalhes = new Dictionary<string, string?>
        {
            ["inicioSemana"] = inicio.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["corte"] = corte.ToString("O", CultureInfo.InvariantCulture),
            ["resultado"] = DetalheAuditoria.Dinheiro(r.ResultadoSemana),       // do cliente
            ["resultadoCasa"] = DetalheAuditoria.Dinheiro(r.ResultadoCasa),   // GGR: o oposto
            ["aPagar"] = DetalheAuditoria.Dinheiro(r.APagar),
            ["somaAbertos"] = DetalheAuditoria.Dinheiro(r.SomaAbertos),
            ["estadoFinal"] = r.NovoEstado.ToString(),
        };
        if (r.PendenciaCriada is { } p)
        {
            detalhes["pendencia"] = DetalheAuditoria.Dinheiro(p.Valor);
            detalhes["prazoPendencia"] = p.Prazo.ToString("O", CultureInfo.InvariantCulture);
        }
        _auditoria?.RegistrarAposAcao(
            new EventoAuditoria(AcaoAuditoria.FechamentoSemana, Ator.Sistema, clientId, null, detalhes, em), _log);
    }

    /// <summary>Corte do fechamento mais recente do cliente, ou null se ele nunca foi fechado.</summary>
    public DateTimeOffset? UltimoCorteFechado(ClientId cliente)
        => _db.Fechamentos.AsNoTracking()
            .Where(f => f.ClientId == cliente.Value)
            .OrderByDescending(f => f.Corte)
            .Select(f => (DateTimeOffset?)f.Corte)
            .FirstOrDefault();

    private FechamentoSemana? FechamentoJaFeito(Guid clientId, DateTimeOffset corte)
        => _db.Fechamentos.AsNoTracking().FirstOrDefault(f => f.ClientId == clientId && f.Corte == corte);

    /// <summary>Corte ja fechado: devolve o que foi apurado, sem pendencia nova e sem pagamento.</summary>
    private FechamentoResultado JaFechado(FechamentoSemana f)
    {
        var estado = _db.Contas.Find(f.ClientId)?.Estado ?? EstadoConta.Ativa;
        return new FechamentoResultado(false, f.Resultado, f.SomaAbertos, -f.SomaAbertos, null, 0m, estado);
    }

    /// <summary>
    /// O gerente registra o pagamento (Pix recebido) dentro do prazo: quita as pendencias abertas do
    /// cliente e a conta Pendente volta para Ativa, numa unica gravacao; depois, audita
    /// PendenciaQuitada com o ator (o gerente). So vale para conta Pendente: conta Bloqueada (prazo
    /// vencido ou bloqueio manual) volta pelo desbloqueio manual, nao por aqui.
    /// </summary>
    /// <param name="agora">Instante do pagamento (decide se o prazo de 72h ja passou).</param>
    /// <param name="auditadoEm">Quando a acao foi feita, para a auditoria. Padrao: o proprio "agora".</param>
    public ResultadoQuitacao QuitarPendencia(ClientId cliente, Ator ator, DateTimeOffset agora, DateTimeOffset? auditadoEm = null)
    {
        var id = cliente.Value;
        var conta = _db.Contas.Find(id);
        var estado = conta?.Estado ?? EstadoConta.Ativa;
        var abertas = _db.Pendencias
            .Where(p => p.ClientId == id && p.Status == StatusPendencia.Aberta)
            .ToList();

        if (estado == EstadoConta.Bloqueada)
            return ResultadoQuitacao.Recusada(estado,
                "a conta está bloqueada (pendência vencida ou bloqueio manual) e não é quitada por aqui: depois do acerto, use o desbloqueio manual");
        if (estado != EstadoConta.Pendente)
            return ResultadoQuitacao.Recusada(estado, abertas.Count == 0
                ? $"o cliente não tem pendência aberta (conta {estado})"
                : $"a conta não está Pendente (estado atual: {estado}): não há o que regularizar por aqui");
        if (abertas.Count == 0)
            return ResultadoQuitacao.Recusada(estado, "o cliente não tem pendência aberta");
        if (abertas.FirstOrDefault(p => p.PrazoEstourado(agora)) is { } vencida)
            return ResultadoQuitacao.Recusada(estado,
                $"o prazo de 72h da pendência já passou ({vencida.Prazo:O}): ela será vencida e a conta bloqueada; depois do acerto, use o desbloqueio manual");

        foreach (var pendencia in abertas)
            pendencia.Quitar();
        conta!.Regularizar();
        _db.SaveChanges();

        var valor = abertas.Sum(p => p.Valor);
        _auditoria?.RegistrarAposAcao(new EventoAuditoria(
            AcaoAuditoria.PendenciaQuitada, ator, id, null,
            new Dictionary<string, string?>
            {
                ["valor"] = DetalheAuditoria.Dinheiro(valor),
                ["pendencias"] = abertas.Count.ToString(CultureInfo.InvariantCulture),
                ["quitadaEm"] = agora.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                ["estadoAnterior"] = estado.ToString(),
            },
            auditadoEm ?? agora), _log);

        return new ResultadoQuitacao(conta.Estado, valor, abertas.Count, null);
    }

    /// <summary>
    /// Vence toda pendencia aberta com prazo anterior a "agora" e bloqueia a conta do cliente (se
    /// ainda nao estava bloqueada): registro de bloqueio e evento de auditoria com o ator Sistema e
    /// motivo "pendência vencida". Devolve quantas pendencias venceram.
    /// </summary>
    public int VencerPendencias(DateTimeOffset agora)
    {
        // O prazo e comparado em memoria (so as pendencias abertas sao carregadas): comparar
        // DateTimeOffset no banco nao funciona no SQLite usado nos testes.
        var vencidas = _db.Pendencias
            .Where(p => p.Status == StatusPendencia.Aberta)
            .ToList()
            .Where(p => p.PrazoEstourado(agora))
            .ToList();

        var bloqueios = new List<(Pendencia Pendencia, EstadoConta Anterior)>();
        foreach (var pendencia in vencidas)
        {
            pendencia.Vencer();
            var conta = _db.Contas.Find(pendencia.ClientId);
            if (conta is not null && conta.Estado != EstadoConta.Bloqueada)
            {
                var anterior = conta.Estado;
                conta.Bloquear();
                // Mesmo papel do bloqueio manual: o detalhe do bloqueio atual, na mesma transacao
                // da Conta (e o que GET /conta mostra), agora com o ator Sistema.
                _db.Bloqueios.Add(new RegistroBloqueio(
                    conta.ClientId, AcaoBloqueio.Bloqueio, MotivoPendenciaVencida,
                    Ator.Sistema.UsuarioId, anterior, agora, Ator.Sistema.Email));
                bloqueios.Add((pendencia, anterior));
            }
        }

        _db.SaveChanges();

        // Depois da transacao, como as demais acoes auditadas.
        foreach (var (pendencia, anterior) in bloqueios)
        {
            _auditoria?.RegistrarAposAcao(new EventoAuditoria(
                AcaoAuditoria.ContaBloqueada, Ator.Sistema, pendencia.ClientId, null,
                new Dictionary<string, string?>
                {
                    ["motivo"] = MotivoPendenciaVencida,
                    ["estadoAnterior"] = anterior.ToString(),
                    ["pendencia"] = DetalheAuditoria.Dinheiro(pendencia.Valor),
                    ["prazoPendencia"] = pendencia.Prazo.ToString("O", CultureInfo.InvariantCulture),
                },
                agora), _log);
        }
        return vencidas.Count;
    }

    private Conta ObterOuCriarConta(Guid clientId, DateTimeOffset agora)
    {
        var conta = _db.Contas.Find(clientId);
        if (conta is null)
        {
            conta = new Conta(clientId, agora);
            _db.Contas.Add(conta);
        }
        return conta;
    }
}
