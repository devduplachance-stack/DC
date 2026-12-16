using System.Text;
using DuplaChance.Shared.Domain;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao.Vitrine;

/// <summary>Uma liga do book para navegar (Ligas Populares, lista de ligas, busca). Id = o que /precos?liga= aceita.</summary>
public sealed record LigaDoCatalogo(string Id, string Nome, string? Pais, string? LogoUrl, string Esporte, int Quantidade, int? Posicao);

/// <summary>Um jogo do book para busca e destaque (so os campos de navegacao; os precos vem do /precos).</summary>
public sealed record JogoDoCatalogo(FixtureId Id, string Mandante, string Visitante, DateTimeOffset Inicio, FixtureStatus Status,
    string? Liga, string? Pais, string LigaId, string Esporte, bool ComOdd);

/// <summary>
/// Catalogo da vitrine, por CICLO do book (PriceBook.Ciclo): jogos e ligas resumidos, recalculados so quando o book muda.
/// Serve as landings por esporte (contagens, ligas populares, destaque), a lista de ligas e a busca, sem percorrer o
/// book a cada request. Sem modelo, sem precos (esses saem do /precos, filtrado).
/// </summary>
public sealed class CatalogoVitrine
{
    private readonly PriceBook _book;
    private readonly VitrineOpcoes _opcoes;
    private readonly object _trava = new();
    private volatile RetratoCatalogo? _retrato;

    private sealed record RetratoCatalogo(long Ciclo, IReadOnlyList<JogoDoCatalogo> Jogos, IReadOnlyList<LigaDoCatalogo> Ligas);

    public CatalogoVitrine(PriceBook book, IOptions<VitrineOpcoes> opcoes) : this(book, opcoes.Value) { }

    public CatalogoVitrine(PriceBook book, VitrineOpcoes opcoes)
    {
        _book = book;
        _opcoes = opcoes;
    }

    /// <summary>Id da liga de um jogo: o sport_key da competicao; sem ele, "liga:{pais}|{liga}".</summary>
    public static string LigaId(Fixture j)
        => Esportes.SportKey(j) is { Length: > 0 } k ? k : $"liga:{j.Pais}|{j.Liga}";

    /// <summary>
    /// Quantas vezes o catalogo foi montado, e quantas A FRIO por uma leitura (request sem nenhum retrato pronto). Com o
    /// AquecimentoVitrine (startup + cada ciclo do feed), a frio e 0: a leitura acha o retrato do ciclo pronto (ou
    /// espera o mesmo calculo, que ja esta rodando).
    /// </summary>
    public long Montagens { get; private set; }
    public long MontagensAFrio { get; private set; }

    /// <summary>Monta agora se o ciclo mudou (pre-aquecimento).</summary>
    public void Aquecer() => Montar(leitura: false);

    private (IReadOnlyList<JogoDoCatalogo> Jogos, IReadOnlyList<LigaDoCatalogo> Ligas) Retrato() => Montar(leitura: true);

    private (IReadOnlyList<JogoDoCatalogo> Jogos, IReadOnlyList<LigaDoCatalogo> Ligas) Montar(bool leitura)
    {
        var ciclo = _book.Ciclo;
        if (_retrato is { } r && r.Ciclo == ciclo) return (r.Jogos, r.Ligas);
        lock (_trava)
        {
            ciclo = _book.Ciclo;
            if (_retrato is { } r2 && r2.Ciclo == ciclo) return (r2.Jogos, r2.Ligas);
            Montagens++;
            if (leitura && _retrato is null) MontagensAFrio++;
            var book = _book.Listar();
            var jogos = book
                .Where(j => j.Jogo.Status is not (FixtureStatus.Finished or FixtureStatus.Abandoned))
                .Select(j => new JogoDoCatalogo(j.Jogo.Id, j.Jogo.Mandante, j.Jogo.Visitante, j.Jogo.Inicio, j.Jogo.Status,
                    j.Jogo.Liga, j.Jogo.Pais, LigaId(j.Jogo), Esportes.DoJogo(j.Jogo),
                    j.Mercados.Any(m => m.Aberto && m.Selecoes.Any(s => s.Preco is { Estado: PriceState.Open }))))
                .ToList();
            var logos = book.GroupBy(j => LigaId(j.Jogo)).ToDictionary(g => g.Key, g => g.Select(x => x.Jogo.LigaLogoUrl).FirstOrDefault(u => u is not null));
            var ligas = jogos.GroupBy(j => j.LigaId)
                .Select(g =>
                {
                    var p = g.First();
                    return new LigaDoCatalogo(g.Key, p.Liga ?? p.Pais ?? g.Key, p.Pais, logos.GetValueOrDefault(g.Key), p.Esporte, g.Count(),
                        _opcoes.Posicao(g.Key.StartsWith("liga:", StringComparison.Ordinal) ? null : g.Key));
                })
                .OrderBy(l => Normalizar(l.Nome), StringComparer.Ordinal).ThenBy(l => l.Id, StringComparer.Ordinal)
                .ToList();
            _retrato = new RetratoCatalogo(ciclo, jogos, ligas);
            return (jogos, ligas);
        }
    }

    /// <summary>Jogos por esporte (o menu: esporte sem jogos fica "em breve").</summary>
    public IReadOnlyDictionary<string, int> Contagens()
    {
        var r = new Dictionary<string, int> { [Esportes.Futebol] = 0, [Esportes.Basquete] = 0, [Esportes.FutebolAmericano] = 0, [Esportes.Tenis] = 0 };
        foreach (var j in Retrato().Jogos) r[j.Esporte] = r.GetValueOrDefault(j.Esporte) + 1;
        return r;
    }

    /// <summary>Jogos ao vivo do esporte (o aviso "N jogos ao vivo" da landing).</summary>
    public int AoVivo(string esporte) => Retrato().Jogos.Count(j => j.Esporte == esporte && j.Status == FixtureStatus.Live);

    /// <summary>Todas as ligas do esporte com jogos (ordem alfabetica, sem acento/caixa).</summary>
    public IReadOnlyList<LigaDoCatalogo> Ligas(string esporte) => Retrato().Ligas.Where(l => l.Esporte == esporte).ToList();

    /// <summary>
    /// Ligas populares do esporte: as da whitelist (Vitrine:LigasPrincipais) com jogos, na ordem dela. Esporte sem liga
    /// na whitelist (ex.: torneio fora dela): as de mais jogos, ate `max`.
    /// </summary>
    public IReadOnlyList<LigaDoCatalogo> LigasPopulares(string esporte, int max = 12)
    {
        var doEsporte = Ligas(esporte);
        var principais = doEsporte.Where(l => l.Posicao is not null).OrderBy(l => l.Posicao).ThenBy(l => l.Nome, StringComparer.Ordinal).ToList();
        return (principais.Count > 0 ? principais : doEsporte.OrderByDescending(l => l.Quantidade).ThenBy(l => l.Nome, StringComparer.Ordinal).ToList())
            .Take(max).ToList();
    }

    /// <summary>
    /// Jogos em destaque do esporte, por regra fixa: so agendados com odd aberta; primeiro o proximo jogo de cada liga
    /// (ligas principais antes, na ordem da whitelist), depois os proximos a comecar, ate `max`. Saem por inicio.
    /// </summary>
    public IReadOnlyList<FixtureId> Destaque(string esporte, int max = 6)
    {
        var candidatos = Retrato().Jogos
            .Where(j => j.Esporte == esporte && j.Status == FixtureStatus.Scheduled && j.ComOdd)
            .OrderBy(j => j.Inicio).ThenBy(j => j.Id.Value, StringComparer.Ordinal)
            .ToList();
        var posicao = Retrato().Ligas.ToDictionary(l => l.Id, l => l.Posicao ?? int.MaxValue);
        var escolhidos = new List<JogoDoCatalogo>();
        foreach (var j in candidatos.GroupBy(j => j.LigaId).Select(g => g.First()).OrderBy(j => posicao.GetValueOrDefault(j.LigaId, int.MaxValue)).ThenBy(j => j.Inicio))
        {
            if (escolhidos.Count >= max) break;
            escolhidos.Add(j);
        }
        foreach (var j in candidatos)
        {
            if (escolhidos.Count >= max) break;
            if (!escolhidos.Contains(j)) escolhidos.Add(j);
        }
        return escolhidos.OrderBy(j => j.Inicio).ThenBy(j => j.Id.Value, StringComparer.Ordinal).Select(j => j.Id).ToList();
    }

    public sealed record ResultadoBusca(string Tipo, string Id, string Titulo, string? Subtitulo, DateTimeOffset? Inicio, string Esporte);

    /// <summary>
    /// Busca por jogo, time ou liga (sem acento/caixa; todas as palavras do termo precisam casar). Ligas primeiro, depois
    /// jogos por inicio. Termo com menos de 2 letras: nada.
    /// </summary>
    public IReadOnlyList<ResultadoBusca> Buscar(string? termo, int limite = 20)
    {
        var palavras = Normalizar(termo ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (palavras.Length == 0 || palavras.Sum(p => p.Length) < 2) return [];
        bool Casa(string texto) { var t = Normalizar(texto); return palavras.All(t.Contains); }

        var (jogos, ligas) = Retrato();
        var r = ligas.Where(l => Casa($"{l.Nome} {l.Pais}"))
            .OrderBy(l => l.Posicao ?? int.MaxValue).ThenByDescending(l => l.Quantidade)
            .Select(l => new ResultadoBusca("liga", l.Id, l.Nome, l.Pais, null, l.Esporte))
            .Concat(jogos.Where(j => Casa($"{j.Mandante} {j.Visitante} {j.Liga}"))
                .OrderBy(j => j.Inicio)
                .Select(j => new ResultadoBusca("jogo", j.Id.Value, $"{j.Mandante} x {j.Visitante}", j.Liga, j.Inicio, j.Esporte)));
        return r.Take(Math.Clamp(limite, 1, 50)).ToList();
    }

    // O app roda em modo de globalizacao invariante (sem ICU: Normalize nao decompoe acentos), entao o mapa e explicito.
    private const string ComAcento = "áàâãäåāăąçćčďéèêëēęěíìîïīłñńňóòôõöøōőřśšşťúùûüūůűýÿźżž";
    private const string SemAcento = "aaaaaaaaacccdeeeeeeeiiiiilnnnoooooooorssstuuuuuuuyyzzz";

    private static string Normalizar(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c0 in s)
        {
            var c = char.ToLowerInvariant(c0);
            var i = ComAcento.IndexOf(c);
            if (i >= 0) c = SemAcento[i];
            else if (c == 'ß') { sb.Append("ss"); continue; }
            sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }
        return sb.ToString();
    }
}
