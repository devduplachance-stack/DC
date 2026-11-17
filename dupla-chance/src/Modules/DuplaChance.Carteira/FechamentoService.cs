using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.EntityFrameworkCore;

namespace DuplaChance.Carteira;

/// <summary>
/// O que aconteceu no fechamento de um cliente. Fechou = false quando este corte ja tinha sido
/// fechado antes para o cliente (nada foi gravado de novo).
/// </summary>
public sealed record FechamentoResultado(
    bool Fechou,
    decimal ResultadoSemana,       // premio - stake dos bilhetes liquidados na semana; negativo = cliente deve
    decimal SomaAbertos,           // stakes dos bilhetes ainda abertos no corte (reservas preservadas)
    decimal SaldoAposCorte,        // saldo do livro-caixa depois da zeragem: -SomaAbertos
    Pendencia? PendenciaCriada,    // so quando o cliente ficou devendo
    decimal APagar,                // o que a casa paga por Pix, fora da plataforma
    EstadoConta NovoEstado);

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

    private readonly CarteiraDbContext _db;
    private readonly IBilheteConsulta _bilhetes;

    public FechamentoService(CarteiraDbContext db, IBilheteConsulta bilhetes)
    {
        _db = db;
        _bilhetes = bilhetes;
    }

    /// <summary>
    /// Fecha a semana (inicioSemana, corte] do cliente. O resultado vem dos bilhetes liquidados
    /// na janela; o credito nao entra na conta. A zeragem leva o saldo a -somaAbertos, para que
    /// a reserva dos bilhetes ainda abertos atravesse o corte. Tudo e gravado num unico
    /// SaveChanges. Fechar o mesmo corte de novo nao grava nada.
    /// </summary>
    public FechamentoResultado FecharSemana(ClientId cliente, DateTimeOffset inicioSemana, DateTimeOffset corte)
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

        return new FechamentoResultado(true, resultado, somaAbertos, -somaAbertos, pendencia, aPagar, conta.Estado);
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
    /// O gerente registra o pagamento (Pix recebido) dentro do prazo: quita a pendencia aberta
    /// do cliente e a conta Pendente volta para Ativa.
    /// </summary>
    public void RegistrarPagamento(ClientId cliente, DateTimeOffset agora)
    {
        var id = cliente.Value;
        var abertas = _db.Pendencias
            .Where(p => p.ClientId == id && p.Status == StatusPendencia.Aberta)
            .ToList();

        if (abertas.Count == 0)
            throw new InvalidOperationException("O cliente nao tem pendencia aberta.");
        if (abertas.Any(p => p.PrazoEstourado(agora)))
            throw new InvalidOperationException(
                "O prazo de 72h da pendencia ja passou: ela deve ser vencida, e a conta so volta por liberacao do gerente.");

        foreach (var pendencia in abertas)
            pendencia.Quitar();

        var conta = _db.Contas.Find(id);
        if (conta is { Estado: EstadoConta.Pendente })
            conta.Regularizar();

        _db.SaveChanges();
    }

    /// <summary>
    /// Vence toda pendencia aberta com prazo anterior a "agora" e bloqueia a conta do cliente.
    /// Devolve quantas pendencias venceram.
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

        foreach (var pendencia in vencidas)
        {
            pendencia.Vencer();
            var conta = _db.Contas.Find(pendencia.ClientId);
            if (conta is not null && conta.Estado != EstadoConta.Bloqueada)
                conta.Bloquear();
        }

        _db.SaveChanges();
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
