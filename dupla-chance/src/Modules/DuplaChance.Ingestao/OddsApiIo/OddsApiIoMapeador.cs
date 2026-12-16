using System.Globalization;
using DuplaChance.Ingestao.Escudos;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>Qual fonte ancorou um mercado (para log e testes).</summary>
/// <param name="DerivadaDe1x2">Dupla chance derivada das probabilidades justas do 1x2 (fallback sem DC nativa); a ancora e a do 1x2.</param>
public sealed record AncoraMercado(MarketId Mercado, string Tipo, NivelReferencia Nivel, IReadOnlyList<string> Casas,
    FamiliaMercado Familia = FamiliaMercado.Resultado3Vias, TierAncora Tier = TierAncora.Sharp, decimal Margem = 0m,
    bool DerivadaDe1x2 = false)
{
    public string Fonte => $"{ReferenciaSemVig.Rotulo(Nivel)}({string.Join("+", Casas)}){(DerivadaDe1x2 ? " derivada do 1x2" : "")}";
}

/// <summary>Lote mapeado do odds-api.io + a ancora de cada mercado.</summary>
public sealed record LoteOddsApiIo(LoteOdds Lote, IReadOnlyList<AncoraMercado> Ancoras);

/// <summary>
/// Contexto da rodada: casas que nao valem (down; degraded salvo AceitarCasaDegradada), o "agora", as
/// opcoes, os niveis da hierarquia ja validados e o precificador (margem por familia x tier).
/// </summary>
public sealed record ContextoMapeamento(
    DateTimeOffset Agora, OddsApiIoOpcoes Opcoes, IReadOnlyList<NivelReferencia> Niveis, IReadOnlySet<string> CasasInvalidas,
    IPrecificador Precificador);

/// <summary>
/// DTO do odds-api.io v3 -> dominio da casa (Fixture, Market, Selection, Price). Funcoes puras: sem HTTP,
/// sem banco, sem relogio, sem log. Ids na convencao das outras fontes ({jogo}:{tipo}:{opcao}), jogo
/// "oi-{id}", CompetitionId "odds-api-io:{sport_key do catalogo}" (Esportes.DoJogo decide o esporte).
///
/// Mercados NATIVOS, com UMA excecao: a Dupla chance. Nativa tem prioridade; sem DC nativa valida de nenhuma casa
/// (Bet365 e Betfair nao precificam DC), ela e DERIVADA das probabilidades JUSTAS do 1x2 (a referencia sem vig
/// que ancorou o 1x2, nunca a odd ofertada): 1X = p_casa + p_empate, 12 = p_casa + p_fora, X2 = p_empate + p_fora
/// (base soma-2), precificada com a margem da familia DuplaChance (= a do 1x2) e o tier da ancora do 1x2; min OddMinima.
/// - futebol: "ML" {home,draw,away} -> "1x2"; "Double Chance" {home=1X, draw=12, away=X2} -> "dupla_chance";
///   "Both Teams To Score" {yes,no} -> "ambas_marcam"; "Totals" {hdp,over,under} -> "total_gols_{L}";
///   "Spread" {hdp(mandante),home,away} -> "handicap_{L}";
/// - basquete/futebol americano (sem empate): "ML" {home,away} -> "vencedor" (linha com draw = invalida);
///   "Totals" -> "total_pontos_{L}"; "Spread" -> "handicap_{L}";
/// - tenis ATP: "ML" -> "vencedor_partida" (liquidado pelos sets); "Totals (Games)" -> "total_games_{L}";
///   "Spread (Games)" -> "handicap_games_{L}". Sem escudos.
/// Cauda longa, SO com Feed:OddsApiIo:LiquidacaoExterna (liquidada pelo POST /settlements/grade, nunca pelo placar):
/// - futebol: "Corners Totals" -> "escanteios_total_{L}"; "Corners Spread" -> "escanteios_handicap_{L}";
///   "Bookings Totals" -> "cartoes_total_{L}"; "Bookings Spread" -> "cartoes_handicap_{L}" (pontos de cartao:
///   amarelo 1, vermelho 2). Linha rest_of_match (ao vivo) sai: nao ha contagem de escanteios para converter.
/// - basquete/NFL com Feed:OddsApiIo:Props: "Player Props" {label, hdp, over, under} -> "prop_{slug do label}_{L}",
///   nome do mercado = o label EXATO servido (o grade exige o label).
///
/// Preco de cada mercado: a referencia sem vig escolhida pela hierarquia (ReferenciaSemVig) entre as
/// cotacoes VALIDAS das casas (casa nao invalida, mercado com updatedAt e nao mais velho que
/// MaxIdadeOddMinutos, todas as selecoes com odd &gt; 1) -> IPrecificador (margem por familia e tier da
/// ancora: varejo = 1 casa so, margem maior). Sem referencia: o mercado fica de fora (odd ausente/velha
/// nunca vira preco). O fator global entra depois, na oferta.
/// </summary>
public static class OddsApiIoMapeador
{
    public const string PrefixoJogo = "oi-";
    public const string PrefixoCompeticao = "odds-api-io:";
    public const string MercadoML = "ML";
    public const string MercadoDuplaChance = "Double Chance";
    public const string MercadoAmbasMarcam = "Both Teams To Score";
    public const string MercadoTotals = "Totals";
    public const string MercadoSpread = "Spread";
    public const string MercadoTotalGames = "Totals (Games)";
    public const string MercadoSpreadGames = "Spread (Games)";
    public const string MercadoEscanteiosTotal = "Corners Totals";
    public const string MercadoEscanteiosSpread = "Corners Spread";
    public const string MercadoCartoesTotal = "Bookings Totals";
    public const string MercadoCartoesSpread = "Bookings Spread";
    public const string MercadoProps = "Player Props";
    public const decimal LinhaAlvoTotalGols = 2.5m;
    public const int MaxPropsPorJogo = 30;

    public static FixtureId IdJogo(long eventId) => new($"{PrefixoJogo}{eventId.ToString(CultureInfo.InvariantCulture)}");

    /// <summary>Id do evento de volta ("oi-123" -> "123"); null se o jogo nao for desta fonte.</summary>
    public static string? IdEvento(FixtureId jogo)
        => jogo.Value.StartsWith(PrefixoJogo, StringComparison.Ordinal) && jogo.Value.Length > PrefixoJogo.Length
            ? jogo.Value[PrefixoJogo.Length..]
            : null;

    public static Fixture MapearJogo(OiEventoOdds e, LigaResolvida liga)
    {
        string m = e.Home?.Trim() ?? "", v = e.Away?.Trim() ?? "";
        var semEscudo = Esportes.SemEscudo(Esportes.DoSportKey(liga.SportKey));
        return new Fixture(
            IdJogo(e.Id),
            $"{PrefixoCompeticao}{liga.SportKey}",
            m,
            v,
            e.Date,
            FixtureStatus.Scheduled,
            Liga: liga.Nome,
            Pais: liga.Pais,
            LigaLogoUrl: semEscudo ? null : SlugEscudo.UrlLiga(liga.SlugEscudo),
            MandanteLogoUrl: semEscudo ? null : SlugEscudo.Url(m),
            VisitanteLogoUrl: semEscudo ? null : SlugEscudo.Url(v));
    }

    /// <summary>
    /// Lote de eventos ja ligados a uma liga do catalogo. Evento sem mandante/visitante, que nao esta
    /// pending ou ja comecou fica fora; evento sem nenhum mercado com referencia tambem.
    /// </summary>
    public static LoteOddsApiIo MontarLote(
        IEnumerable<(OiEventoOdds Evento, LigaResolvida Liga)> eventos, ContextoMapeamento ctx)
    {
        var jogos = new List<Fixture>();
        var mercados = new List<Market>();
        var selecoes = new List<Selection>();
        var precos = new List<Price>();
        var ancoras = new List<AncoraMercado>();
        var vistos = new HashSet<long>();

        foreach (var (e, liga) in eventos)
        {
            if (!vistos.Add(e.Id) || string.IsNullOrWhiteSpace(e.Home) || string.IsNullOrWhiteSpace(e.Away)) continue;
            if (e.Status is { } st && !string.Equals(st, "pending", StringComparison.OrdinalIgnoreCase)) continue;
            if (e.Date <= ctx.Agora) continue;

            var jogo = MapearJogo(e, liga);
            var antes = mercados.Count;
            MapearMercados(jogo, e, ctx, mercados, selecoes, precos, ancoras);
            if (mercados.Count > antes) jogos.Add(jogo);
        }
        return new LoteOddsApiIo(new LoteOdds(jogos, mercados, selecoes, precos), ancoras);
    }

    /// <summary>Selecao de um mercado: id da casa, rotulo, campo do odds-api.io (+ campo alternativo).</summary>
    private sealed record Opcao(string Id, string Rotulo, string Campo, string? Alternativo = null)
    {
        public string CampoLay => "lay" + char.ToUpperInvariant(Campo[0]) + Campo[1..];
        public string CampoDepth => "depth" + char.ToUpperInvariant(Campo[0]) + Campo[1..];
    }

    /// <param name="aoVivo">
    /// Ao vivo (WebSocket): mercados marcados AoVivo (abertos so com o jogo Live), idade maxima da odd =
    /// MaxIdadeOddAoVivoSegundos. Spread de futebol com basis rest_of_match (linha sobre os gols DEPOIS da
    /// aposta) vira a linha do jogo inteiro pelo placar corrente (doc: rest_of_match 0 a 1-0 = full_match -1);
    /// sem placar, a linha fica de fora.
    /// </param>
    public static void MapearMercados(
        Fixture jogo, OiEventoOdds e, ContextoMapeamento ctx,
        List<Market> mercados, List<Selection> selecoes, List<Price> precos, List<AncoraMercado> ancoras,
        bool aoVivo = false, (int Casa, int Fora)? placar = null)
    {
        string m = jogo.Mandante, v = jogo.Visitante;
        var esporte = Esportes.DoJogo(jogo);
        var semEmpate = Esportes.SemEmpate(esporte);
        var tenis = esporte == Esportes.Tenis;
        var o = ctx.Opcoes;
        var n = Math.Max(1, o.LinhasTotais);

        // Mercado `nome` de cada casa valida (nao invalida, com updatedAt recente).
        // porGols=false: mercado que nao e de gols (escanteios/cartoes): linha rest_of_match sai (sem placar dele).
        List<(string Casa, OiMercado Mercado)> DasCasas(string nome, bool porGols = true)
        {
            var r = new List<(string, OiMercado)>();
            foreach (var (casa, lista) in e.Bookmakers ?? new())
            {
                if (ctx.CasasInvalidas.Contains(casa)) continue;
                var mk = lista?.FirstOrDefault(x => string.Equals(x.Name?.Trim(), nome, StringComparison.OrdinalIgnoreCase));
                if (mk?.Odds is not { Count: > 0 } || !Recente(mk.UpdatedAt, ctx, aoVivo)) continue;
                r.Add((casa, ComLinhaDoJogoInteiro(mk, porGols ? placar : null)));
            }
            return r;
        }

        // Referencia sem vig do mercado (null = sem cotacao valida: o mercado fica de fora).
        Referencia? Adicionar(string tipo, string nome, Opcao[] opcoes, IEnumerable<(string Casa, OiMercado Mk, OiLinha Linha)> linhas, decimal alvo = 1m)
        {
            var cotacoes = linhas.Select(x => Cotacao(x.Casa, x.Mk, x.Linha, opcoes)).Where(c => c is not null).Cast<CotacaoCasa>().ToList();
            if (ReferenciaSemVig.Escolher(cotacoes, o.Referencia, ctx.Niveis, alvo) is not { } r) return null;
            Publicar(tipo, nome, opcoes, r);
            return r;
        }

        // Mercado + selecoes + precos (prob. justa -> precificador) + ancora.
        void Publicar(string tipo, string nome, Opcao[] opcoes, Referencia r, bool derivada = false)
        {
            var mercadoId = new MarketId($"{jogo.Id.Value}:{tipo}");
            var asOf = r.AtualizadoEm ?? ctx.Agora;
            var familia = FamiliasMercado.DoTipo(tipo, esporte);
            mercados.Add(new Market(mercadoId, jogo.Id, tipo, nome, PriceState.Open, AoVivo: aoVivo));
            for (var i = 0; i < opcoes.Length; i++)
            {
                var selecaoId = new SelectionId($"{mercadoId.Value}:{opcoes[i].Id}");
                selecoes.Add(new Selection(selecaoId, mercadoId, opcoes[i].Rotulo));
                precos.Add(new Price(selecaoId, ctx.Precificador.Ofertar(r.Probabilidades[i], familia, r.Tier),
                    PriceState.Open, asOf.ToUnixTimeSeconds(), asOf));
            }
            ancoras.Add(new AncoraMercado(mercadoId, tipo, r.Nivel, r.Casas, familia, r.Tier, ctx.Precificador.Margem(familia, r.Tier), derivada));
        }

        // Moneyline / 1 linha so (sem hdp): a 1a linha do mercado de cada casa.
        IEnumerable<(string, OiMercado, OiLinha)> Primeira(string nome)
            => DasCasas(nome).Select(x => (x.Casa, x.Mercado, x.Mercado.Odds![0]));

        if (semEmpate)
        {
            // Linha com draw num esporte sem empate: nao da para saber o que a casa paga no empate -> invalida.
            var ml = Primeira(MercadoML).Where(x => !x.Item3.Tem("draw"));
            Adicionar(tenis ? TheOddsApi.TheOddsApiMapeador.TipoVencedorTenis : "vencedor", "Vencedor",
                [new("casa", m, "home"), new("fora", v, "away")], ml);
        }
        else
        {
            var r1x2 = Adicionar("1x2", "Resultado final",
                [new("casa", m, "home"), new("empate", "Empate", "draw"), new("fora", v, "away")], Primeira(MercadoML));
            // Nativa: home=1X, draw=12, away=X2 (doc do order book/Retabet); aceita tambem chaves "1X/12/X2".
            Opcao[] opDc = [new("1x", $"{m} ou empate", "home", "1X"), new("12", $"{m} ou {v}", "draw", "12"), new("x2", $"Empate ou {v}", "away", "X2")];
            if (Adicionar("dupla_chance", "Dupla chance", opDc, Primeira(MercadoDuplaChance), alvo: 2m) is null && r1x2 is not null)
                Publicar("dupla_chance", "Dupla chance", opDc, DuplaChanceDe1x2(r1x2), derivada: true);
            Adicionar("ambas_marcam", "Ambas marcam",
                [new("sim", "Sim", "yes"), new("nao", "Não", "no")], Primeira(MercadoAmbasMarcam));
        }

        // Totais por linha (hdp): as N linhas com referencia mais proximas do alvo (gols 2.5) ou da principal.
        var (tipoTotal, nomeTotal, unidade) = tenis ? ("total_games", "Total de games", " games")
            : semEmpate ? ("total_pontos", "Total de pontos", "") : ("total_gols", "Total de gols", "");
        var opTotal = (string l) => new Opcao[] { new("mais", $"Mais de {l}{unidade}", "over"), new("menos", $"Menos de {l}{unidade}", "under") };
        foreach (var (linha, grupo) in Linhas(DasCasas(tenis ? MercadoTotalGames : MercadoTotals), opTotal("x"), ctx, n,
                     semEmpate ? null : LinhaAlvoTotalGols))
        {
            var l = Linha(linha);
            Adicionar($"{tipoTotal}_{l}", $"{nomeTotal} {l}", opTotal(l), grupo);
        }

        // Handicap: hdp e a linha do MANDANTE (doc: "Handicaps are stated for the home side").
        var opHcp = (string lm, string lv) => tenis
            ? new Opcao[] { new("casa", $"{m} {lm} games", "home"), new("fora", $"{v} {lv} games", "away") }
            : new Opcao[] { new("casa", $"{m} {lm}", "home"), new("fora", $"{v} {lv}", "away") };
        foreach (var (linha, grupo) in Linhas(DasCasas(tenis ? MercadoSpreadGames : MercadoSpread), opHcp("x", "x"), ctx, n, null))
        {
            string lm = LinhaComSinal(linha), lv = LinhaComSinal(-linha);
            if (tenis)
                Adicionar($"handicap_games_{lm}", $"Handicap de games ({m} {lm})", opHcp(lm, lv), grupo);
            else
                Adicionar($"handicap_{lm}", $"Handicap ({m} {lm})", opHcp(lm, lv), grupo);
        }

        if (!o.LiquidacaoExterna) return;

        // Escanteios e cartoes (futebol): preco justo pela mesma hierarquia (Bet365 sozinha = varejo) e margem
        // da familia exotica (9%). Liquidados pelo /settlements/grade.
        if (esporte == Esportes.Futebol)
        {
            foreach (var (prefixo, nomeBase, sufixo, mTotal, mSpread) in new[]
                     {
                         ("escanteios", "escanteios", " escanteios", MercadoEscanteiosTotal, MercadoEscanteiosSpread),
                         ("cartoes", "cartões (pontos)", " pontos", MercadoCartoesTotal, MercadoCartoesSpread),
                     })
            {
                var opT = (string l) => new Opcao[] { new("mais", $"Mais de {l}{sufixo}", "over"), new("menos", $"Menos de {l}{sufixo}", "under") };
                foreach (var (linha, grupo) in Linhas(DasCasas(mTotal, porGols: false), opT("x"), ctx, n, null))
                {
                    var l = Linha(linha);
                    Adicionar($"{prefixo}_total_{l}", $"Total de {nomeBase} {l}", opT(l), grupo);
                }
                var opH = (string lm, string lv) => new Opcao[] { new("casa", $"{m} {lm}", "home"), new("fora", $"{v} {lv}", "away") };
                foreach (var (linha, grupo) in Linhas(DasCasas(mSpread, porGols: false), opH("x", "x"), ctx, n, null))
                {
                    string lm = LinhaComSinal(linha), lv = LinhaComSinal(-linha);
                    Adicionar($"{prefixo}_handicap_{lm}", $"Handicap de {nomeBase} ({m} {lm})", opH(lm, lv), grupo);
                }
            }
        }

        // Player Props (basquete/NFL; o grade nao liquida prop de futebol): desligado por padrao.
        if (o.Props && semEmpate && !tenis)
        {
            var porLabel = DasCasas(MercadoProps, porGols: false)
                .SelectMany(c => c.Mercado.Odds!.Select(l => (c.Casa, Mk: c.Mercado, Linha: l)))
                .Where(x => !string.IsNullOrWhiteSpace(x.Linha.Texto("label")) && x.Linha.LinhaHdp() is not null)
                .GroupBy(x => (Label: x.Linha.Texto("label")!.Trim(), Hdp: x.Linha.LinhaHdp()!.Value))
                .OrderBy(g => g.Key.Label, StringComparer.Ordinal).ThenBy(g => g.Key.Hdp)
                .Take(MaxPropsPorJogo);
            foreach (var g in porLabel)
            {
                var l = Linha(g.Key.Hdp);
                var op = new Opcao[] { new("mais", $"Mais de {l}", "over"), new("menos", $"Menos de {l}", "under") };
                Adicionar($"prop_{Slug(g.Key.Label)}_{l}", g.Key.Label, op,
                    g.GroupBy(x => x.Casa).Select(cg => cg.First()));
            }
        }
    }

    /// <summary>
    /// Dupla chance a partir da referencia JUSTA do 1x2 (casa, empate, fora; soma 1): 1X = casa+empate,
    /// 12 = casa+fora, X2 = empate+fora (soma 2). Mesma ancora (nivel, casas, tier, hora) do 1x2.
    /// </summary>
    public static Referencia DuplaChanceDe1x2(Referencia r1x2)
    {
        var p = r1x2.Probabilidades;
        return r1x2 with { Probabilidades = [p[0] + p[1], p[0] + p[2], p[1] + p[2]] };
    }

    /// <summary>Slug ascii minusculo (sem ':' nem '_', que separam id e linha).</summary>
    public static string Slug(string texto)
    {
        var norm = texto.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder();
        foreach (var ch in norm)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    /// <summary>
    /// Agrupa as linhas (hdp) de todas as casas; fica com as `n` que tem referencia: as mais proximas do
    /// alvo ou, sem alvo, da mais equilibrada (probabilidade sem vig mais perto de 50%). Ordem crescente.
    /// </summary>
    private static IEnumerable<(decimal Linha, List<(string Casa, OiMercado Mk, OiLinha Linha)> Grupo)> Linhas(
        List<(string Casa, OiMercado Mercado)> casas, Opcao[] opcoes, ContextoMapeamento ctx, int n, decimal? alvo)
    {
        var grupos = casas
            .SelectMany(c => c.Mercado.Odds!.Where(l => l.LinhaHdp() is not null).Select(l => (c.Casa, Mk: c.Mercado, Linha: l)))
            .GroupBy(x => x.Linha.LinhaHdp()!.Value)
            .Select(g => (Linha: g.Key, Grupo: g.GroupBy(x => x.Casa).Select(cg => cg.First()).ToList()))
            .Select(g => (g.Linha, g.Grupo, Ref: ReferenciaSemVig.Escolher(
                g.Grupo.Select(x => Cotacao(x.Casa, x.Mk, x.Linha, opcoes)).Where(c => c is not null).Cast<CotacaoCasa>().ToList(),
                ctx.Opcoes.Referencia, ctx.Niveis)))
            .Where(g => g.Ref is not null)
            .ToList();
        if (grupos.Count == 0) return [];
        var centro = alvo ?? grupos.OrderBy(g => Math.Abs(g.Ref!.Probabilidades[0] - 0.5m)).ThenBy(g => Math.Abs(g.Linha)).First().Linha;
        return grupos
            .OrderBy(g => Math.Abs(g.Linha - centro)).ThenBy(g => g.Linha)
            .Take(n)
            .OrderBy(g => g.Linha)
            .Select(g => (g.Linha, g.Grupo))
            .ToList();
    }

    /// <summary>Cotacao de uma casa numa linha; null se faltar odd valida em alguma selecao.</summary>
    private static CotacaoCasa? Cotacao(string casa, OiMercado mk, OiLinha linha, Opcao[] opcoes)
    {
        var odds = new decimal[opcoes.Length];
        var lay = new decimal[opcoes.Length];
        var prof = new decimal[opcoes.Length];
        bool temLay = true, temProf = true;
        for (var i = 0; i < opcoes.Length; i++)
        {
            var op = opcoes[i];
            var odd = linha.Numero(op.Campo) ?? (op.Alternativo is { } alt ? linha.Numero(alt) : null);
            if (odd is not > 1m) return null;
            odds[i] = odd.Value;
            if (linha.Numero(op.CampoLay) is { } l) lay[i] = l; else temLay = false;
            if (linha.Numero(op.CampoDepth) is { } d) prof[i] = d; else temProf = false;
        }
        return new CotacaoCasa(casa, odds, temLay ? lay : null, temProf ? prof : null, mk.UpdatedAt);
    }

    /// <summary>updatedAt presente e nao mais velho que MaxIdadeOddMinutos (ao vivo: MaxIdadeOddAoVivoSegundos).</summary>
    public static bool Recente(DateTimeOffset? atualizadoEm, ContextoMapeamento ctx, bool aoVivo = false)
        => atualizadoEm is { } t && ctx.Agora - t <= (aoVivo
            ? TimeSpan.FromSeconds(Math.Max(10, ctx.Opcoes.MaxIdadeOddAoVivoSegundos))
            : TimeSpan.FromMinutes(Math.Max(1, ctx.Opcoes.MaxIdadeOddMinutos)));

    /// <summary>
    /// Linhas com basis rest_of_match (Spread de futebol ao vivo em Bet365, SBOBET, ON Sharp...) convertidas para
    /// o jogo inteiro: hdp_jogo = hdp - (gols casa - gols fora). Sem placar, saem. Outras linhas, iguais.
    /// </summary>
    private static OiMercado ComLinhaDoJogoInteiro(OiMercado mk, (int Casa, int Fora)? placar)
    {
        if (mk.Odds!.All(l => !string.Equals(l.Texto("basis"), "rest_of_match", StringComparison.OrdinalIgnoreCase)))
            return mk;
        var linhas = new List<OiLinha>();
        foreach (var l in mk.Odds!)
        {
            if (!string.Equals(l.Texto("basis"), "rest_of_match", StringComparison.OrdinalIgnoreCase)) { linhas.Add(l); continue; }
            if (placar is not { } p || l.LinhaHdp() is not { } hdp) continue;
            var campos = new Dictionary<string, System.Text.Json.JsonElement>(l.Campos!)
            {
                ["hdp"] = System.Text.Json.JsonSerializer.SerializeToElement(hdp - (p.Casa - p.Fora)),
                ["basis"] = System.Text.Json.JsonSerializer.SerializeToElement("full_match"),
            };
            linhas.Add(new OiLinha { Campos = campos });
        }
        return mk with { Odds = linhas };
    }

    private static string Linha(decimal linha) => linha.ToString("0.0#", CultureInfo.InvariantCulture);

    private static string LinhaComSinal(decimal linha) => linha > 0 ? $"+{Linha(linha)}" : Linha(linha);
}
