using System.Globalization;
using System.Threading.Channels;
using DuplaChance.Shared.Contracts;

namespace DuplaChance.Ingestao;

/// <summary>Um evento do canal de tempo real (um por mudanca). Id = "{epoca}-{seq}".</summary>
/// <param name="Tipo">selecao | mercado | catalogo | recarregar | aovivo (ver BarramentoPrecos).</param>
public sealed record EventoPreco(string Id, long Seq, string Tipo, object Dados);

/// <summary>Delta de selecao: a odd OFERTADA (fator global aplicado), a mesma de /api/ingestao/precos e do aceite.</summary>
public sealed record EventoSelecaoResposta(string Selecao, string Mercado, string Jogo, decimal? Odd, string? Estado, long? Versao);

/// <summary>Mercado abriu ou fechou (suspenso, jogo comecou/encerrou).</summary>
public sealed record EventoMercadoResposta(string Mercado, string Jogo, bool Aberto);

/// <summary>
/// Placar/relogio/status de um jogo ao vivo (odds-api.io WS). SegundosJogados e o relogio no momento do evento: com
/// RelogioRodando o cliente conta para frente sozinho. Status: live | settled | cancelled (fim: o jogo sai do ao vivo).
/// </summary>
public sealed record EventoAoVivoResposta(
    string Jogo, string Status, int? PlacarCasa, int? PlacarFora, int? Minuto, int? SegundosJogados, bool? RelogioRodando, bool Suspenso);

/// <summary>Sem dados: o cliente recarrega /api/ingestao/precos (catalogo mudou, ou perdeu eventos).</summary>
public sealed record EventoRecarregarResposta(string Motivo);

/// <summary>
/// Barramento em memoria dos deltas do price book para o SSE (GET /api/ingestao/precos/stream).
/// Assina PriceBook.Mudou (odd, estado, mercado aberto/fechado, catalogo) e IAjusteOddsPort.Alterado
/// (fator global: reemite todos os precos) e entrega cada evento a todos os assinantes (um por conexao).
/// <list type="bullet">
/// <item>Thread-safe: publicar e assinar passam pela mesma trava, entao quem assina com Last-Event-ID
/// recebe o replay e depois os novos, sem buraco nem repeticao.</item>
/// <item>Reconexao: guarda os ultimos <see cref="CapacidadeHistorico"/> eventos. Last-Event-ID desta epoca
/// e ainda no historico: replay do que veio depois. Epoca diferente (API reiniciou) ou antigo demais:
/// um "recarregar" (o cliente busca o book inteiro de novo).</item>
/// <item>Assinante lento (fila cheia) e desligado com "recarregar" em vez de segurar memoria: o cliente
/// reconecta e recarrega.</item>
/// </list>
/// Instancia unica: com varias instancias, cada uma so empurra os deltas do proprio book.
/// </summary>
public sealed class BarramentoPrecos
{
    public const int CapacidadeHistorico = 4096;
    public const int CapacidadeAssinante = 2048;

    public const string TipoSelecao = "selecao";
    public const string TipoMercado = "mercado";
    public const string TipoCatalogo = "catalogo";
    public const string TipoRecarregar = "recarregar";
    public const string TipoAoVivo = "aovivo";

    private readonly PriceBookOddsPort _odds;
    private readonly object _trava = new();
    private readonly Queue<EventoPreco> _historico = new();
    private readonly HashSet<Assinatura> _assinantes = new();
    private long _seq;

    /// <summary>Muda a cada processo: Last-Event-ID de antes de um restart nao e confundido com o atual.</summary>
    public string Epoca { get; } = Guid.NewGuid().ToString("N")[..8];

    public BarramentoPrecos(PriceBook book, PriceBookOddsPort odds, IAjusteOddsPort ajuste)
    {
        _odds = odds;
        book.Mudou += Publicar;
        // O fator vale para todas as odds: o book reemite todos os precos (sob a trava dele, na ordem certa).
        ajuste.Alterado += book.ReemitirPrecos;
    }

    public int Assinantes
    {
        get { lock (_trava) return _assinantes.Count; }
    }

    /// <summary>
    /// Nova assinatura. ultimoId (Last-Event-ID): replay do que veio depois dele, ou "recarregar" se nao der.
    /// Descartar a assinatura (Dispose) tira o assinante.
    /// </summary>
    public Assinatura Assinar(string? ultimoId = null)
    {
        var canal = Channel.CreateBounded<EventoPreco>(new BoundedChannelOptions(CapacidadeAssinante)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait, // TryWrite falha com a fila cheia: ai desligamos
        });
        var a = new Assinatura(this, canal);

        lock (_trava)
        {
            if (!string.IsNullOrWhiteSpace(ultimoId))
            {
                if (SeqDesta(ultimoId) is { } desde && PodeRepetir(desde))
                {
                    foreach (var e in _historico.Where(e => e.Seq > desde))
                        if (!canal.Writer.TryWrite(e)) return Estourar(a, "fila cheia no replay");
                }
                else
                {
                    canal.Writer.TryWrite(Recarregar("eventos perdidos (reinicio ou desconexao longa)"));
                }
            }
            _assinantes.Add(a);
        }
        return a;
    }

    private Assinatura Estourar(Assinatura a, string motivo)
    {
        a.Canal.Writer.TryComplete();
        a.Estourou = motivo;
        return a;
    }

    /// <summary>Seq do id se for desta epoca ("{epoca}-{seq}"); senao null.</summary>
    private long? SeqDesta(string id)
    {
        var i = id.LastIndexOf('-');
        return i > 0 && id[..i] == Epoca && long.TryParse(id[(i + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n
            : null;
    }

    /// <summary>Da para repetir a partir de `desde` se nada depois dele saiu do historico (e nao e do futuro).</summary>
    private bool PodeRepetir(long desde)
        => desde <= _seq && (desde >= _seq || (_historico.Count > 0 && _historico.Peek().Seq <= desde + 1));

    private EventoPreco Recarregar(string motivo)
        => new($"{Epoca}-{_seq}", _seq, TipoRecarregar, new EventoRecarregarResposta(motivo));

    /// <summary>Delta do book -> um evento por mudanca. Roda sob a trava do book: so enfileira.</summary>
    private void Publicar(MudancasBook delta)
    {
        lock (_trava)
        {
            foreach (var m in delta.Mercados)
                Emitir(TipoMercado, new EventoMercadoResposta(m.Mercado.Value, m.Jogo.Value, m.Aberto));
            foreach (var s in delta.Selecoes)
            {
                var p = _odds.Ofertar(s.Preco);
                Emitir(TipoSelecao, new EventoSelecaoResposta(
                    s.Selecao.Value, s.Mercado.Value, s.Jogo.Value, p?.Odd, p?.Estado.ToString(), p?.Version));
            }
            // Depois dos deltas: entrou/saiu jogo, mercado ou selecao; o cliente recarrega a lista.
            if (delta.CatalogoMudou)
                Emitir(TipoCatalogo, new EventoRecarregarResposta("catálogo mudou"));
        }
    }

    /// <summary>Placar/relogio/status ao vivo (fora do book: vem do ProcessadorAoVivo).</summary>
    public void PublicarAoVivo(EventoAoVivoResposta evento)
    {
        lock (_trava)
            Emitir(TipoAoVivo, evento);
    }

    private void Emitir(string tipo, object dados)
    {
        var e = new EventoPreco($"{Epoca}-{++_seq}", _seq, tipo, dados);
        _historico.Enqueue(e);
        while (_historico.Count > CapacidadeHistorico) _historico.Dequeue();

        List<Assinatura>? lentos = null;
        foreach (var a in _assinantes)
            if (!a.Canal.Writer.TryWrite(e))
                (lentos ??= []).Add(a);
        foreach (var a in lentos ?? [])
        {
            _assinantes.Remove(a);
            Estourar(a, "cliente lento (fila cheia)");
        }
    }

    private void Remover(Assinatura a)
    {
        lock (_trava)
            _assinantes.Remove(a);
        a.Canal.Writer.TryComplete();
    }

    /// <summary>Uma conexao SSE. Leia de <see cref="Leitor"/>; Dispose ao fechar a conexao.</summary>
    public sealed class Assinatura : IDisposable
    {
        private readonly BarramentoPrecos _barramento;
        internal Channel<EventoPreco> Canal { get; }

        internal Assinatura(BarramentoPrecos barramento, Channel<EventoPreco> canal)
        {
            _barramento = barramento;
            Canal = canal;
        }

        public ChannelReader<EventoPreco> Leitor => Canal.Reader;

        /// <summary>Preenchido quando o barramento desligou o assinante (fila cheia): mandar "recarregar" e fechar.</summary>
        public string? Estourou { get; internal set; }

        public void Dispose() => _barramento.Remover(this);
    }
}
