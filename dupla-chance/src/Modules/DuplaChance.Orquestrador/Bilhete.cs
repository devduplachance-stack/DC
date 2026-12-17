using System.Security.Cryptography;
using System.Text;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Orquestrador;

// Gravado como inteiro: nunca renumerar. Depois de liquidado, o status sai do retorno (ValorPago) contra o
// stake: Ganho = voltou mais que o stake; Devolvido = voltou exatamente o stake (anulada, push); Perdido =
// voltou menos (0, ou parte, ex.: meia-derrota numa linha de quarto).
// Cashout (aditivo): o cliente encerrou a aposta antes da liquidacao, pelo valor que a casa ofertou (ValorPago).
public enum StatusBilhete { Aberto = 1, Ganho = 2, Perdido = 3, Devolvido = 4, Cashout = 5 }

/// <summary>
/// Bilhete aceito. Guarda o que o cliente apostou e a odd total travada no aceite.
/// O valor ja foi reservado no livro-caixa com a chave "aposta:&lt;Id&gt;".
/// </summary>
public sealed class Bilhete
{
    private Bilhete() { } // EF

    public Bilhete(
        Guid id, Guid clientId, string requestId, BetType tipo, decimal valor, decimal oddTotal,
        decimal premioPotencial, bool mesaDeRisco, string? motivoRisco, DateTimeOffset criadoEm,
        IEnumerable<BilheteSelecao> selecoes)
    {
        Id = id;
        ClientId = clientId;
        RequestId = requestId;
        Tipo = tipo;
        Valor = valor;
        OddTotal = oddTotal;
        PremioPotencial = premioPotencial;
        MesaDeRisco = mesaDeRisco;
        MotivoRisco = motivoRisco;
        CriadoEm = criadoEm;
        Status = StatusBilhete.Aberto;
        Selecoes = selecoes.ToList();
    }

    public Guid Id { get; private set; }
    public Guid ClientId { get; private set; }
    public string RequestId { get; private set; } = default!;   // idempotencia: unico por cliente
    public BetType Tipo { get; private set; }
    public StatusBilhete Status { get; private set; }
    public decimal Valor { get; private set; }
    public decimal OddTotal { get; private set; }
    public decimal PremioPotencial { get; private set; }        // Valor x OddTotal, em centavos
    public bool MesaDeRisco { get; private set; }               // aceito, mas marcado para a mesa de risco
    public string? MotivoRisco { get; private set; }
    public DateTimeOffset CriadoEm { get; private set; }
    public DateTimeOffset? LiquidadoEm { get; private set; }    // nulo enquanto o bilhete esta Aberto

    /// <summary>
    /// Retorno creditado na liquidacao (premio do Ganho, stake do Devolvido, 0 do Perdido). Nulo enquanto
    /// Aberto. Na multipla com perna devolvida, o Ganho paga menos que o PremioPotencial (perna vale 1).
    /// </summary>
    public decimal? ValorPago { get; private set; }
    public List<BilheteSelecao> Selecoes { get; private set; } = new();

    // ----- Criar Aposta (same-game): o modelo que precificou o combo, para re-precificar se uma perna anular -----
    public double? ModeloLambdaCasa { get; private set; }
    public double? ModeloLambdaFora { get; private set; }
    public double? ModeloRho { get; private set; }
    /// <summary>Margem SGM aplicada no aceite (margem do 1x2 + pontos).</summary>
    public decimal? MargemCombinada { get; private set; }
    /// <summary>Odd do combo ANTES do fator global; OddTotal / OddBaseCombinada = o fator vigente no aceite.</summary>
    public decimal? OddBaseCombinada { get; private set; }

    public ParametrosModeloGols? ModeloCombinada => ModeloLambdaCasa is { } c && ModeloLambdaFora is { } f && ModeloRho is { } r
        ? new ParametrosModeloGols(c, f, r) : null;

    public void DefinirCriarAposta(ParametrosModeloGols modelo, decimal margem, decimal oddBase)
    {
        ModeloLambdaCasa = modelo.LambdaCasa;
        ModeloLambdaFora = modelo.LambdaFora;
        ModeloRho = modelo.Rho;
        MargemCombinada = margem;
        OddBaseCombinada = oddBase;
    }

    /// <summary>
    /// Resultado da CASA (GGR) neste bilhete: stake - retorno creditado. A casa fica NEGATIVA quando o
    /// cliente ganha (aposta 100, recebe 124,50: -24,50), zero no void e +stake quando o cliente perde.
    /// Nulo enquanto Aberto. Nao e gravado (EF ignora); ver ResultadoFinanceiro.
    /// </summary>
    public decimal? ResultadoCasa => Status == StatusBilhete.Aberto ? null
        : ResultadoFinanceiro.Casa(Valor, ResultadoFinanceiro.Retorno(Status, ValorPago, PremioPotencial));

    /// <summary>Aberto -> Ganho, pagando o premio travado no aceite. Quem credita e quem liquida (LiquidacaoService).</summary>
    public void MarcarGanho(DateTimeOffset agora) => Liquidar(StatusBilhete.Ganho, PremioPotencial, agora);

    /// <summary>Aberto -> Perdido. Nao gera lancamento: o valor da aposta ja saiu no aceite.</summary>
    public void MarcarPerdido(DateTimeOffset agora) => Liquidar(StatusBilhete.Perdido, 0m, agora);

    /// <summary>
    /// Aberto -> Ganho, Perdido ou Devolvido com o retorno calculado (ver CalculoRetorno). Quem credita o
    /// retorno e quem liquida, antes de marcar.
    /// </summary>
    public void Liquidar(StatusBilhete destino, decimal valorPago, DateTimeOffset agora)
    {
        if (destino == StatusBilhete.Aberto)
            throw new ArgumentOutOfRangeException(nameof(destino), "Liquidar exige Ganho, Perdido ou Devolvido.");
        if (Status != StatusBilhete.Aberto)
            throw new InvalidOperationException($"Bilhete ja liquidado: {Status} -> {destino}.");
        Status = destino;
        ValorPago = valorPago;
        LiquidadoEm = agora;
    }

    /// <summary>
    /// Aberto -> Cashout: o cliente encerrou antes da liquidacao pelo valor ofertado. Quem credita e o CashoutService,
    /// antes de marcar (mesma ordem da liquidacao). As pernas seguem sendo apuradas no fim de jogo (so registro).
    /// </summary>
    public void EncerrarPorCashout(decimal valor, DateTimeOffset agora)
    {
        if (valor <= 0m)
            throw new ArgumentOutOfRangeException(nameof(valor), "O valor do cashout deve ser positivo.");
        if (Status != StatusBilhete.Aberto)
            throw new InvalidOperationException($"Bilhete ja encerrado: {Status} -> Cashout.");
        Status = StatusBilhete.Cashout;
        ValorPago = valor;
        LiquidadoEm = agora;
    }

    /// <summary>
    /// Id do bilhete derivado do cliente + identificador da requisicao. A mesma requisicao sempre
    /// da o mesmo Id, entao a chave "aposta:&lt;Id&gt;" da reserva tambem se repete e a carteira
    /// nao debita duas vezes, mesmo que o processo caia entre a reserva e a gravacao do bilhete.
    /// </summary>
    public static Guid IdPara(Guid clientId, string requestId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{clientId:N}:{requestId}"));
        return new Guid(hash.AsSpan(0, 16));
    }
}

/// <summary>Uma selecao do bilhete, com a odd que valeu no aceite.</summary>
public sealed class BilheteSelecao
{
    private BilheteSelecao() { } // EF

    public BilheteSelecao(string fixtureId, string marketId, string selectionId, decimal odd, long versaoVista)
    {
        FixtureId = fixtureId;
        MarketId = marketId;
        SelectionId = selectionId;
        Odd = odd;
        VersaoVista = versaoVista;
    }

    public long Id { get; private set; }
    public Guid BilheteId { get; private set; }
    public string FixtureId { get; private set; } = default!;
    public string MarketId { get; private set; } = default!;
    public string SelectionId { get; private set; } = default!;
    public decimal Odd { get; private set; }
    public long VersaoVista { get; private set; }

    // Congelado no aceite (o bilhete se desenha sozinho, sem o book). Nulo em bilhete antigo que o book ja
    // nao tinha quando o preenchimento rodou.
    public string? Mandante { get; private set; }
    public string? Visitante { get; private set; }
    public string? Competicao { get; private set; }
    public string? NomeMercado { get; private set; }
    public string? RotuloSelecao { get; private set; }
    /// <summary>Linha do mercado (total, handicap), se tiver: 2.5, -0.75...</summary>
    public decimal? Linha { get; private set; }

    /// <summary>
    /// O jogo terminou, mas o mercado nao e liquidavel automaticamente (desconhecido): a selecao fica sem
    /// resultado, esperando o gerente (rota manual). Nada de devolver calado.
    /// </summary>
    public bool AguardandoManual { get; private set; }

    /// <summary>
    /// CLV/hold: prob. JUSTA (sem margem) do preco aceito (a que a casa publicou junto da odd). Null = fonte sem prob.
    /// justa ou perna de bloco same-game (a odd do bloco e combinada). Hold teorico da selecao = 1 - Odd x ProbJustaAceite.
    /// </summary>
    public decimal? ProbJustaAceite { get; private set; }

    /// <summary>CLV: prob. justa de FECHAMENTO (ultimo preco pre-jogo), gravada na liquidacao. CLV = Odd x fechamento - 1.</summary>
    public decimal? ProbJustaFechamento { get; private set; }

    public void RegistrarProbJustaAceite(decimal? prob) => ProbJustaAceite ??= prob is > 0m and < 1m ? Math.Round(prob.Value, 6) : null;

    /// <summary>Grava o fechamento (so a primeira vez). True se gravou.</summary>
    public bool RegistrarFechamento(decimal? prob)
    {
        if (ProbJustaFechamento is not null || prob is not (> 0m and < 1m)) return false;
        ProbJustaFechamento = Math.Round(prob.Value, 6);
        return true;
    }

    /// <summary>Grava o que o cliente viu (nomes e linha). So preenche o que ainda esta vazio.</summary>
    public bool Descrever(string? mandante, string? visitante, string? competicao, string? nomeMercado, string? rotuloSelecao, decimal? linha)
    {
        var antes = (Mandante, Visitante, Competicao, NomeMercado, RotuloSelecao, Linha);
        Mandante ??= mandante;
        Visitante ??= visitante;
        Competicao ??= competicao;
        NomeMercado ??= nomeMercado;
        RotuloSelecao ??= rotuloSelecao;
        Linha ??= linha;
        return antes != (Mandante, Visitante, Competicao, NomeMercado, RotuloSelecao, Linha);
    }

    /// <summary>Segura a selecao para a liquidacao manual. Devolve true so na primeira vez (para alertar uma vez).</summary>
    public bool MarcarAguardandoManual(PlacarFinal placar)
    {
        if (AguardandoManual || Resultado is not null)
            return false;
        AguardandoManual = true;
        PlacarCasa = placar.Casa;
        PlacarFora = placar.Fora;
        return true;
    }

    /// <summary>
    /// Liquidacao externa (cauda longa via /settlements/grade): ultima vez que a selecao foi enviada ao grade.
    /// Persistido para o reenvio (no maximo 1x/min) sobreviver a reinicio.
    /// </summary>
    public DateTimeOffset? GradeEnviadoEm { get; private set; }

    /// <summary>Quando o grade desistiu (ingradavel e final) e a selecao foi entregue ao gerente. Persistido: um alerta so.</summary>
    public DateTimeOffset? EncaminhadaAoGerenteEm { get; private set; }

    public void RegistrarEnvioGrade(DateTimeOffset agora) => GradeEnviadoEm = agora;

    /// <summary>Marca a entrega ao gerente. True so na primeira vez (para alertar uma vez, mesmo apos reinicio).</summary>
    public bool MarcarEncaminhadaAoGerente(DateTimeOffset agora)
    {
        if (EncaminhadaAoGerenteEm is not null || Resultado is not null)
            return false;
        EncaminhadaAoGerenteEm = agora;
        return true;
    }

    /// <summary>Resultado da selecao pelo placar final (nulo enquanto o jogo dela nao terminou).</summary>
    public SettlementResult? Resultado { get; private set; }
    public decimal? FatorDevolucao { get; private set; }
    public int? PlacarCasa { get; private set; }
    public int? PlacarFora { get; private set; }

    /// <summary>Grava o resultado e o placar final do jogo. Uma vez so: resultado ja gravado nao muda.</summary>
    public bool Apurar(ResultadoSelecao resultado, PlacarFinal? placar)
    {
        if (Resultado is not null)
            return false;
        Resultado = resultado.Resultado;
        FatorDevolucao = resultado.FatorDevolucao;
        PlacarCasa = placar?.Casa ?? PlacarCasa;
        PlacarFora = placar?.Fora ?? PlacarFora;
        AguardandoManual = false;
        return true;
    }

    /// <summary>Resultado ja apurado, no formato do avaliador (nulo se ainda nao).</summary>
    public ResultadoSelecao? ResultadoApurado
        => Resultado is { } r ? new ResultadoSelecao(r, FatorDevolucao ?? 0m) : null;

    // ===== ADITIVO: perna same-game (bloco "Criar aposta" dentro de um bilhete de pernas) =====
    // Null = selecao simples (a perna e ela mesma). Preenchido = a selecao e um mercado de um BLOCO same-game:
    // todas as selecoes do bloco tem o mesmo indice e os mesmos parametros (odd do bloco, odd base, margem e
    // modelo de gols do aceite), para o bloco ser liquidado como unidade e re-precificado se um mercado anular.

    /// <summary>Indice do bloco same-game no bilhete (1, 2...); null = perna simples.</summary>
    public int? PernaSameGame { get; private set; }
    /// <summary>Odd ofertada do bloco (com o fator global): a odd com que a perna entra no produto.</summary>
    public decimal? OddPerna { get; private set; }
    /// <summary>Odd do bloco antes do fator global (OddPerna / OddBasePerna = o fator do aceite).</summary>
    public decimal? OddBasePerna { get; private set; }
    public decimal? MargemPerna { get; private set; }
    public double? PernaLambdaCasa { get; private set; }
    public double? PernaLambdaFora { get; private set; }
    public double? PernaRho { get; private set; }

    public ParametrosModeloGols? ModeloPerna => PernaLambdaCasa is { } c && PernaLambdaFora is { } f && PernaRho is { } r
        ? new ParametrosModeloGols(c, f, r) : null;

    public void DefinirPernaSameGame(int perna, ParametrosModeloGols modelo, decimal margem, decimal oddPerna, decimal oddBase)
    {
        PernaSameGame = perna;
        OddPerna = oddPerna;
        OddBasePerna = oddBase;
        MargemPerna = margem;
        PernaLambdaCasa = modelo.LambdaCasa;
        PernaLambdaFora = modelo.LambdaFora;
        PernaRho = modelo.Rho;
    }
}

/// <summary>
/// Bilhete de PERNAS (aditivo): uma aposta, um valor, odd total = PRODUTO das odds das pernas. Perna = uma
/// selecao simples OU um bloco same-game (varios mercados do mesmo jogo, precificados por correlacao).
/// <list type="bullet">
/// <item>Perna simples: como na multipla (ganha = odd, anulada = 1, meio resultado = o multiplicador).</item>
/// <item>Bloco same-game, como UNIDADE: qualquer mercado perdido = perna perdida; todos ganhos = odd do bloco;
/// todos anulados = 1; ganhos + anulados = bloco re-precificado nos ganhos (mesmo modelo, margem e fator do aceite,
/// teto na odd do bloco).</item>
/// </list>
/// Depois, o CalculoRetorno de sempre: qualquer perna perdida = Perdido na hora (mesmo com outras pendentes);
/// todas anuladas = Devolvido.
/// </summary>
public static class CalculoPernas
{
    public static bool TemBlocoSameGame(Bilhete b) => b.Selecoes.Any(s => s.PernaSameGame is not null);

    public static (StatusBilhete Status, decimal ValorPago) Calcular(Bilhete b)
        => CalculoRetorno.Calcular(b.Valor, Pernas(b));

    /// <summary>Cada perna como (odd, resultado), na ordem do bilhete: simples como estao, blocos resolvidos.</summary>
    public static IReadOnlyList<(decimal Odd, ResultadoSelecao? Resultado)> Pernas(Bilhete b)
    {
        var pernas = new List<(decimal, ResultadoSelecao?)>();
        foreach (var g in b.Selecoes.GroupBy(s => s.PernaSameGame is { } p ? $"sgm:{p}" : $"sel:{s.SelectionId}"))
        {
            var lista = g.ToList();
            pernas.Add(lista[0].PernaSameGame is null ? (lista[0].Odd, lista[0].ResultadoApurado) : Bloco(b.Id, lista));
        }
        return pernas;
    }

    /// <summary>Bloco same-game como uma perna: (odd com que entra no produto, resultado da perna).</summary>
    public static (decimal Odd, ResultadoSelecao? Resultado) Bloco(Guid bilhete, IReadOnlyList<BilheteSelecao> bloco)
    {
        var p = bloco[0];
        var odd = p.OddPerna ?? throw new InvalidOperationException($"Bilhete {bilhete}: bloco same-game sem odd.");
        if (bloco.Any(s => s.Resultado is SettlementResult.Lost or SettlementResult.HalfLost))
            return (odd, ResultadoSelecao.Perdida);
        if (bloco.Any(s => s.Resultado is null or SettlementResult.Pending))
            return (odd, null);
        if (bloco.All(s => s.Resultado == SettlementResult.Void))
            return (1m, ResultadoSelecao.Devolvida);
        if (bloco.All(s => s.Resultado == SettlementResult.Won))
            return (odd, ResultadoSelecao.Ganha);

        if (p.ModeloPerna is not { } modelo || p.MargemPerna is not { } margem || p.OddBasePerna is not { } oddBase || oddBase <= 0)
            throw new InvalidOperationException($"Bilhete {bilhete}: bloco same-game sem os parametros do modelo.");
        var ganhas = bloco.Where(s => s.Resultado is SettlementResult.Won or SettlementResult.HalfWon).ToList();
        return (CalculoCriarAposta.Reprecificar(bilhete, modelo, margem, odd, oddBase, ganhas), ResultadoSelecao.Ganha);
    }
}

/// <summary>
/// A direcao do dinheiro de um bilhete liquidado, num lugar so. Dois pontos de vista, sempre opostos:
/// <list type="bullet">
/// <item>Cliente: retorno - stake (o resultadoSemana do fechamento e a soma disto: positivo = casa paga).</item>
/// <item>Casa (GGR): stake - retorno (negativo na semana em que o cliente ganha).</item>
/// </list>
/// </summary>
public static class ResultadoFinanceiro
{
    /// <summary>
    /// Retorno creditado. Bilhete liquidado antes do ValorPago existir: o Ganho pagava o premio potencial,
    /// o Devolvido o stake (nao ha: o backfill preencheu) e o Perdido nada.
    /// </summary>
    public static decimal Retorno(StatusBilhete status, decimal? valorPago, decimal premioPotencial)
        => valorPago ?? (status == StatusBilhete.Ganho ? premioPotencial : 0m);

    /// <summary>Resultado do cliente: retorno - stake.</summary>
    public static decimal Cliente(decimal stake, decimal retorno) => retorno - stake;

    /// <summary>Resultado da casa (GGR): stake - retorno.</summary>
    public static decimal Casa(decimal stake, decimal retorno) => stake - retorno;
}

/// <summary>
/// Retorno do bilhete (funcao pura). ValorPago = total devolvido ao cliente, em qualquer desfecho:
/// - qualquer perna perdida: Perdido, 0;
/// - falta perna: ainda Aberto;
/// - senao stake x produto dos multiplicadores (odd da ganha, 1 da devolvida, (odd+1)/2 da meio ganha,
///   1/2 da meio perdida), em centavos como o PremioPotencial do aceite. Status (o selo; o dinheiro e so
///   o ValorPago):
///   - Devolvido SOMENTE no void puro (todas as pernas anuladas), a mesma regra do extrato;
///   - retorno &gt;= stake: Ganho. Inclui o empate apurado (ex.: perna ganha a 2.00 x meia-derrota x0.5 =
///     stake): o bilhete foi apurado, nao cancelado, e nao perdeu;
///   - retorno &lt; stake: Perdido (ex.: meia-derrota).
/// Assim o resultado do cliente e sempre ValorPago - stake, e o da casa o oposto (fechamento semanal).
/// </summary>
public static class CalculoRetorno
{
    public static (StatusBilhete Status, decimal ValorPago) Calcular(
        decimal stake, IReadOnlyList<(decimal Odd, ResultadoSelecao? Resultado)> pernas)
    {
        if (pernas.Any(p => p.Resultado?.Resultado == SettlementResult.Lost))
            return (StatusBilhete.Perdido, 0m);
        if (pernas.Any(p => p.Resultado is null))
            return (StatusBilhete.Aberto, 0m);

        var fator = pernas.Aggregate(1m, (acc, p) => acc * p.Resultado!.Multiplicador(p.Odd));
        var valorPago = Math.Round(stake * fator, 2, MidpointRounding.AwayFromZero);
        var voidPuro = pernas.All(p => p.Resultado!.Resultado == SettlementResult.Void);
        var status = voidPuro ? StatusBilhete.Devolvido
            : valorPago >= stake ? StatusBilhete.Ganho
            : StatusBilhete.Perdido;
        return (status, valorPago);
    }
}

/// <summary>
/// Resultado final de um jogo, gravado quando ele encerra (evento da fonte de resultados): a reconciliacao
/// periodica liquida a partir daqui se o evento em memoria se perder (ex.: a API reiniciou). Uma linha por
/// jogo; o primeiro resultado vale (liquidacao e uma vez so).
/// </summary>
public sealed class ResultadoJogo
{
    private ResultadoJogo() { } // EF

    public ResultadoJogo(string jogoId, int placarCasa, int placarFora, StatusEncerramento status,
        IEnumerable<string>? mercadosAnulados, DateTimeOffset encerradoEm, DateTimeOffset registradoEm,
        int? setsCasa = null, int? setsFora = null, string? vencedorDesistencia = null,
        int? intervaloCasa = null, int? intervaloFora = null)
    {
        IntervaloCasa = intervaloCasa;
        IntervaloFora = intervaloFora;
        VencedorDesistencia = vencedorDesistencia;
        SetsCasa = setsCasa;
        SetsFora = setsFora;
        JogoId = jogoId;
        PlacarCasa = placarCasa;
        PlacarFora = placarFora;
        Status = status;
        MercadosAnulados = mercadosAnulados?.ToList() is { Count: > 0 } m ? string.Join('\n', m) : null;
        EncerradoEm = encerradoEm;
        RegistradoEm = registradoEm;
    }

    public string JogoId { get; private set; } = default!;
    public int PlacarCasa { get; private set; }
    public int PlacarFora { get; private set; }
    /// <summary>Tenis: sets de cada jogador (o placar acima e em games). Null nos outros esportes.</summary>
    public int? SetsCasa { get; private set; }
    public int? SetsFora { get; private set; }
    /// <summary>Tenis, Status Desistencia: quem avanca ("casa"/"fora"). Null nos demais.</summary>
    public string? VencedorDesistencia { get; private set; }
    /// <summary>Futebol: gols de cada time no 1o tempo (mercados de tempo). Null sem intervalo na fonte.</summary>
    public int? IntervaloCasa { get; private set; }
    public int? IntervaloFora { get; private set; }
    public StatusEncerramento Status { get; private set; }
    /// <summary>Mercados anulados pela fonte, um por linha (null = nenhum).</summary>
    public string? MercadosAnulados { get; private set; }
    public DateTimeOffset EncerradoEm { get; private set; }
    public DateTimeOffset RegistradoEm { get; private set; }

    public IReadOnlyList<string> ListaMercadosAnulados => MercadosAnulados?.Split('\n') ?? [];
}

/// <summary>
/// Retorno do Criar Aposta (same-game): o combo e UMA unidade, liquidada pelo placar final.
/// - qualquer perna perdida: Perdido, 0;
/// - falta perna: Aberto;
/// - todas ganhas: stake x odd do combo (travada no aceite);
/// - todas anuladas: Devolvido, stake;
/// - ganhas + anuladas (ex.: handicap/total inteiro empatado na linha): o combo e RE-PRECIFICADO nas pernas que
///   ganharam, com o MESMO modelo e a mesma margem do aceite, e o mesmo fator global (OddTotal / OddBaseCombinada);
///   nunca acima da odd original. Paga stake x odd re-precificada.
/// Meio resultado (linha de quarto) nao existe aqui: o aceite recusa linha de quarto.
/// </summary>
public static class CalculoCriarAposta
{
    public static (StatusBilhete Status, decimal ValorPago, decimal? OddLiquidada) Calcular(Bilhete b)
    {
        var pernas = b.Selecoes;
        if (pernas.Any(p => p.Resultado is SettlementResult.Lost or SettlementResult.HalfLost))
            return (StatusBilhete.Perdido, 0m, null);
        if (pernas.Any(p => p.Resultado is null or SettlementResult.Pending))
            return (StatusBilhete.Aberto, 0m, null);
        if (pernas.All(p => p.Resultado == SettlementResult.Void))
            return (StatusBilhete.Devolvido, b.Valor, 1m);
        if (pernas.All(p => p.Resultado == SettlementResult.Won))
            return (StatusBilhete.Ganho, Math.Round(b.Valor * b.OddTotal, 2, MidpointRounding.AwayFromZero), b.OddTotal);

        var odd = OddReprecificada(b, pernas.Where(p => p.Resultado is SettlementResult.Won or SettlementResult.HalfWon).ToList());
        var valor = Math.Round(b.Valor * odd, 2, MidpointRounding.AwayFromZero);
        return (valor >= b.Valor ? StatusBilhete.Ganho : StatusBilhete.Perdido, valor, odd);
    }

    /// <summary>Odd do combo so com as pernas restantes: mesmo modelo, mesma margem, mesmo fator; teto = odd original.</summary>
    public static decimal OddReprecificada(Bilhete b, IReadOnlyList<BilheteSelecao> restantes)
    {
        if (b.ModeloCombinada is not { } modelo || b.MargemCombinada is not { } margem || b.OddBaseCombinada is not { } oddBase || oddBase <= 0)
            throw new InvalidOperationException($"Bilhete {b.Id}: Criar Aposta sem os parametros do modelo.");
        return Reprecificar(b.Id, modelo, margem, b.OddTotal, oddBase, restantes);
    }

    /// <summary>
    /// Odd de um combo same-game so com as pernas restantes: mesmo modelo e margem; o mesmo fator global do aceite
    /// (oddOfertada / oddBase); teto = a odd ofertada original, piso 1.
    /// </summary>
    public static decimal Reprecificar(Guid bilhete, ParametrosModeloGols modelo, decimal margem, decimal oddOfertada, decimal oddBase,
        IReadOnlyList<BilheteSelecao> restantes)
    {
        var pernas = restantes.Select(s => AvaliadorMercado.TipoEOpcao(s.FixtureId, s.MarketId, s.SelectionId)).ToList();
        var p = ModeloGols.ProbabilidadeConjuntaMercados(ModeloGols.Matriz(modelo), pernas)
            ?? throw new InvalidOperationException($"Bilhete {bilhete}: perna fora do modelo na re-precificacao.");
        var baseRestante = ModeloGols.OddComMargem(p, margem);
        var ofertada = Math.Round(baseRestante * (oddOfertada / oddBase), 2, MidpointRounding.AwayFromZero);
        return Math.Clamp(ofertada, 1m, oddOfertada);
    }
}
