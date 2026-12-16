using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DuplaChance.Orquestrador;

/// <summary>Regras de aceite (secao "Aceite").</summary>
public sealed class AceiteOpcoes
{
    public const string Secao = "Aceite";

    /// <summary>
    /// Atraso do aceite ao vivo: a aposta com selecao ao vivo espera este tempo e so entra se, depois
    /// dele, o mercado continua aberto e a odd continua a mesma (protege contra quem ve o lance antes
    /// da suspensao chegar). 0 = sem espera (as checagens valem igual).
    /// </summary>
    public int AtrasoAceiteAoVivoSegundos { get; set; } = 2;
}

/// <summary>Espera do aceite ao vivo (abstraida para os testes simularem o que muda durante ela).</summary>
public interface IEsperaAceiteAoVivo
{
    void Esperar(TimeSpan tempo);
}

public sealed class EsperaAceiteAoVivo : IEsperaAceiteAoVivo
{
    public void Esperar(TimeSpan tempo)
    {
        if (tempo > TimeSpan.Zero)
            Thread.Sleep(tempo);
    }
}

/// <summary>
/// Motor de aceitacao: conta -> catalogo da casa -> precos da casa -> risco -> credito -> reserva + bilhete.
/// Para no primeiro passo que recusar. Na duvida, recusa (sem preco aberto vigente, nao aceita).
/// Fala com os outros modulos so pelas portas do Shared.
/// </summary>
public sealed class BetAcceptanceService : IBetAcceptanceService
{
    /// <summary>Inicio fixo do motivo da regra "uma selecao por jogo" (o front e os testes se apoiam nele).</summary>
    public const string PrefixoMotivoMesmoJogo = "múltipla aceita uma seleção por jogo";

    /// <summary>
    /// "múltipla aceita uma seleção por jogo: Flamengo x Corinthians tem 2 seleções no bilhete. Remova uma ou aposte
    /// em simples (combinar seleções do mesmo jogo será o Criar Aposta)."
    /// </summary>
    public static string MotivoMesmoJogo(SelectionLink exemplo, int quantas)
    {
        var jogo = exemplo.Mandante is { Length: > 0 } m && exemplo.Visitante is { Length: > 0 } v ? $"{m} x {v}" : exemplo.FixtureId.Value;
        return $"{PrefixoMotivoMesmoJogo}: {jogo} tem {quantas} seleções no bilhete. Remova uma ou aposte em simples "
               + "(combinar seleções do mesmo jogo será o Criar Aposta).";
    }

    private readonly OrquestradorDbContext _db;
    private readonly IContaPort _contas;
    private readonly IOddsIngestionPort _odds;
    private readonly IRiskEvaluator _risco;
    private readonly IWalletService _carteira;
    private readonly TimeProvider _relogio;
    private readonly TimeSpan _atrasoAoVivo;
    private readonly IEsperaAceiteAoVivo _espera;
    private readonly ICriarApostaPort? _criarAposta;

    public BetAcceptanceService(
        OrquestradorDbContext db, IContaPort contas, IOddsIngestionPort odds, IRiskEvaluator risco,
        IWalletService carteira, TimeProvider relogio,
        IOptions<AceiteOpcoes>? opcoes = null, IEsperaAceiteAoVivo? espera = null, ICriarApostaPort? criarAposta = null)
    {
        _criarAposta = criarAposta;
        _atrasoAoVivo = TimeSpan.FromSeconds(Math.Max(0, (opcoes?.Value ?? new AceiteOpcoes()).AtrasoAceiteAoVivoSegundos));
        _espera = espera ?? new EsperaAceiteAoVivo();
        _db = db;
        _contas = contas;
        _odds = odds;
        _risco = risco;
        _carteira = carteira;
        _relogio = relogio;
    }

    public PlacementResult Apostar(BetSlipInput aposta)
    {
        if (string.IsNullOrWhiteSpace(aposta.RequestId))
            return Recusar("identificador da requisição ausente");

        // Idempotencia: a mesma requisicao devolve o bilhete que ela ja gerou, sem reservar de novo.
        var bilheteId = Bilhete.IdPara(aposta.Cliente.Value, aposta.RequestId);
        var existente = _db.Bilhetes.AsNoTracking().FirstOrDefault(b => b.Id == bilheteId);
        if (existente is not null)
            return Aceito(existente);

        var invalido = Validar(aposta);
        if (invalido is not null)
            return Recusar(invalido);

        // 1) Conta: so a Bloqueada nao aposta.
        if (!_contas.PodeApostar(aposta.Cliente))
            return Recusar("conta bloqueada");

        if (aposta.Tipo == BetType.CriarAposta)
            return ApostarCriarAposta(aposta, bilheteId);

        // 2) Catalogo da casa: o mercado e o jogo de cada selecao vem do book, nunca do cliente.
        var vinculos = new List<SelectionLink>(aposta.Selecoes.Count);
        foreach (var s in aposta.Selecoes)
        {
            var vinculo = _odds.ObterVinculo(s.SelectionId);
            if (vinculo is null)
                return Recusar("seleção indisponível");
            vinculos.Add(vinculo);
        }

        // Selecoes do mesmo jogo sao correlacionadas: multiplicar as odds pagaria a mais.
        // (Aposta combinada do mesmo jogo, com odd propria, e o "Criar Aposta", que fica para depois.)
        // Regra da multipla PADRAO (entre jogos): UMA selecao por jogo. Mensagem diz qual jogo repetiu.
        if (aposta.Tipo == BetType.Multipla
            && vinculos.GroupBy(v => v.FixtureId).FirstOrDefault(g => g.Count() > 1) is { } repetido)
            return Recusar(MotivoMesmoJogo(repetido.First(), repetido.Count()));

        // 3) Precos da casa: jogo ainda nao comecou, mercado aberto, selecao disponivel e odd igual a
        //    que o cliente viu. O inicio vem do catalogo da casa e o "agora" do relogio do app: esta e a
        //    defesa que vale, independente do que o front mostra ou de o feed ja ter atualizado o status.
        //    Selecao ao vivo (o book diz: mercado in-play de jogo Live) nao tem o corte do inicio; o
        //    bloqueio dela e a suspensao do mercado, checada aqui e de novo depois do atraso (3b).
        var agora = _relogio.GetUtcNow();
        var selecoes = new List<BilheteSelecao>(aposta.Selecoes.Count);
        var oddTotal = 1m;
        for (var i = 0; i < aposta.Selecoes.Count; i++)
        {
            var s = aposta.Selecoes[i];
            var vinculo = vinculos[i];

            if (!vinculo.AoVivo && vinculo.InicioJogo is { } inicio && inicio <= agora)
                return Recusar("jogo já começou");

            var preco = _odds.ObterPrecoAtual(s.SelectionId);
            if (ChecarPreco(vinculo, preco, s.OddVista) is { } motivo)
                return Recusar(motivo);
            if (preco is null)
                return Recusar("seleção indisponível"); // ChecarPreco ja recusa; aqui so para o compilador

            // A odd e os ids que valem sao os da casa; os ids de jogo e mercado do cliente sao ignorados.
            oddTotal *= preco.Odd;
            var selecao = new BilheteSelecao(
                vinculo.FixtureId.Value, vinculo.MarketId.Value, vinculo.SelectionId.Value, preco.Odd, preco.Version);
            // O bilhete congela o que o cliente viu: se desenha sozinho depois, mesmo sem o jogo no book.
            selecao.Descrever(vinculo.Mandante, vinculo.Visitante, vinculo.Competicao, vinculo.NomeMercado, vinculo.RotuloSelecao,
                AvaliadorMercado.LinhaDoTipo(AvaliadorMercado.TipoEOpcao(
                    vinculo.FixtureId.Value, vinculo.MarketId.Value, vinculo.SelectionId.Value).Tipo));
            selecoes.Add(selecao);
        }

        // 3b) Ao vivo: espera o atraso de aceite e confere de novo as selecoes ao vivo. Suspendeu (gol,
        //     escanteio...) ou a odd mexeu nesse meio tempo -> recusa, como na primeira checagem.
        if (vinculos.Any(v => v.AoVivo))
        {
            _espera.Esperar(_atrasoAoVivo);
            for (var i = 0; i < aposta.Selecoes.Count; i++)
            {
                var vinculo = vinculos[i];
                if (!vinculo.AoVivo)
                    continue;
                var s = aposta.Selecoes[i];
                if (ChecarPreco(vinculo, _odds.ObterPrecoAtual(s.SelectionId), s.OddVista) is { } motivo)
                    return Recusar(motivo);
            }
        }

        // 4) Risco: Recusar para aqui; Descarregar aceita, mas marca o bilhete para a mesa de risco.
        var decisao = _risco.Avaliar(new BetContext(aposta, oddTotal));
        if (decisao.Resultado == RiskOutcome.Recusar)
            return Recusar(decisao.Motivo ?? "recusada pelo risco");
        var mesaDeRisco = decisao.Resultado == RiskOutcome.Descarregar;

        // 5) Credito.
        if (!_carteira.TemCredito(aposta.Cliente, aposta.Valor))
            return Recusar("crédito insuficiente");

        // 6) Reserva (idempotente pela chave) e grava o bilhete Aberto.
        _carteira.ReservarAposta(aposta.Cliente, aposta.Valor, $"aposta:{bilheteId}");

        var premioPotencial = Math.Round(aposta.Valor.Amount * oddTotal, 2, MidpointRounding.AwayFromZero);
        var bilhete = new Bilhete(
            bilheteId, aposta.Cliente.Value, aposta.RequestId, aposta.Tipo, aposta.Valor.Amount, oddTotal,
            premioPotencial, mesaDeRisco, mesaDeRisco ? decisao.Motivo : null,
            _relogio.GetUtcNow(), selecoes);

        return Gravar(bilhete);
    }

    private PlacementResult Gravar(Bilhete bilhete)
    {
        _db.Bilhetes.Add(bilhete);
        try
        {
            _db.SaveChanges();
        }
        catch (DbUpdateException)
        {
            // Corrida: a mesma requisicao chegou duas vezes ao mesmo tempo e a outra gravou antes.
            _db.Entry(bilhete).State = EntityState.Detached;
            var gravado = _db.Bilhetes.AsNoTracking().FirstOrDefault(b => b.Id == bilhete.Id);
            if (gravado is null)
                throw; // a falha foi outra coisa
            return Aceito(gravado);
        }

        return Aceito(bilhete);
    }

    /// <summary>
    /// Criar Aposta (same-game, pre-jogo): a casa cota de novo (ICriarApostaPort valida escopo, jogo unico,
    /// mercados abertos e a compatibilidade das pernas) e confere a odd COMBINADA vista. A odd do bilhete e a do
    /// combo (probabilidade conjunta do modelo de gols), NUNCA o produto das pernas. O risco ve essa odd. O
    /// bilhete guarda os parametros do modelo para re-precificar se uma perna anular na liquidacao.
    /// </summary>
    private PlacementResult ApostarCriarAposta(BetSlipInput aposta, Guid bilheteId)
    {
        if (_criarAposta is null)
            return Recusar("Criar Aposta indisponível");
        var r = _criarAposta.Cotar(aposta.Selecoes.Select(s => s.SelectionId).ToList());
        if (r.Cotacao is not { } c)
            return Recusar(r.Motivo ?? "Criar Aposta recusado");
        if (c.Inicio <= _relogio.GetUtcNow())
            return Recusar("jogo já começou");
        if (aposta.OddCombinadaVista is not { } vista)
            return Recusar("informe a odd combinada do Criar Aposta");
        if (vista != c.Odd)
            return Recusar("odd mudou");

        var selecoes = c.Pernas.Select(p =>
        {
            var s = new BilheteSelecao(c.Jogo.Value, p.MarketId.Value, p.SelectionId.Value, p.OddReferencia, 0);
            s.Descrever(c.Mandante, c.Visitante, c.Competicao, p.NomeMercado, p.Rotulo, p.Linha);
            return s;
        }).ToList();

        var decisao = _risco.Avaliar(new BetContext(aposta, c.Odd));
        if (decisao.Resultado == RiskOutcome.Recusar)
            return Recusar(decisao.Motivo ?? "recusada pelo risco");
        var mesaDeRisco = decisao.Resultado == RiskOutcome.Descarregar;

        if (!_carteira.TemCredito(aposta.Cliente, aposta.Valor))
            return Recusar("crédito insuficiente");
        _carteira.ReservarAposta(aposta.Cliente, aposta.Valor, $"aposta:{bilheteId}");

        var bilhete = new Bilhete(
            bilheteId, aposta.Cliente.Value, aposta.RequestId, BetType.CriarAposta, aposta.Valor.Amount, c.Odd,
            Math.Round(aposta.Valor.Amount * c.Odd, 2, MidpointRounding.AwayFromZero), mesaDeRisco,
            mesaDeRisco ? decisao.Motivo : null, _relogio.GetUtcNow(), selecoes);
        bilhete.DefinirCriarAposta(c.Modelo, c.Margem, c.OddBase);
        return Gravar(bilhete);
    }

    /// <summary>Mercado aberto, selecao com preco aberto e odd igual a vista; senao o motivo da recusa.</summary>
    private string? ChecarPreco(SelectionLink vinculo, Price? preco, decimal oddVista)
    {
        if (!_odds.MercadoAberto(vinculo.MarketId))
            return "mercado fechado";
        if (preco is null || preco.Estado != PriceState.Open || preco.Odd <= 1m)
            return "seleção indisponível";
        if (preco.Odd != oddVista)
            return "odd mudou";
        return null;
    }

    private static string? Validar(BetSlipInput aposta)
    {
        if (aposta.Valor.Amount <= 0m)
            return "valor da aposta deve ser positivo";

        return aposta.Tipo switch
        {
            BetType.Simples when aposta.Selecoes.Count == 1 => null,
            BetType.Simples => "aposta simples deve ter exatamente uma seleção",
            BetType.Multipla when aposta.Selecoes.Count >= 2 => null,
            BetType.Multipla => "aposta múltipla deve ter pelo menos duas seleções",
            BetType.CriarAposta when aposta.Selecoes.Count >= 2 => null,
            BetType.CriarAposta => "Criar Aposta precisa de pelo menos duas seleções do mesmo jogo",
            _ => "tipo de aposta não suportado",
        };
    }

    private static PlacementResult Aceito(Bilhete b) => new(
        b.MesaDeRisco ? PlacementStatus.EnviadaParaDescarrego : PlacementStatus.Aceita,
        new BetId(b.Id), b.OddTotal, new Money(b.PremioPotencial), b.MotivoRisco);

    private static PlacementResult Recusar(string motivo)
        => new(PlacementStatus.Recusada, null, null, null, motivo);
}
