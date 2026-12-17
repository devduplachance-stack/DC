using System.Globalization;
using DuplaChance.Ingestao.Escudos;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Shared.Domain;

namespace DuplaChance.Ingestao.OddsApiIo;

/// <summary>Qual fonte ancorou um mercado (para log e testes).</summary>
/// <param name="DerivadaDe1x2">Dupla chance / Empate anula derivados das probabilidades justas do 1x2; a ancora e a do 1x2.</param>
/// <param name="DoModelo">Precificado pelo modelo de gols calibrado no 1x2 justo (+ totais); a ancora e a do 1x2.</param>
/// <param name="DesvioNativa">Sanity-check da DC: maior |p derivada - p da DC nativa de-vigada| (null sem nativa).</param>
public sealed record AncoraMercado(MarketId Mercado, string Tipo, NivelReferencia Nivel, IReadOnlyList<string> Casas,
    FamiliaMercado Familia = FamiliaMercado.Resultado3Vias, TierAncora Tier = TierAncora.Sharp, decimal Margem = 0m,
    bool DerivadaDe1x2 = false, bool DoModelo = false, decimal? DesvioNativa = null, bool ReconstruidoDaDc = false)
{
    public string Fonte => $"{ReferenciaSemVig.Rotulo(Nivel)}({string.Join("+", Casas)}){(ReconstruidoDaDc ? " reconstruido da dupla chance" : "")}{(DerivadaDe1x2 ? " derivada do 1x2" : "")}{(DoModelo ? " via modelo de gols" : "")}";
}

/// <summary>Lote mapeado do odds-api.io + a ancora de cada mercado (+ o status do modelo de gols por jogo).</summary>
public sealed record LoteOddsApiIo(LoteOdds Lote, IReadOnlyList<AncoraMercado> Ancoras, IReadOnlyList<StatusModeloJogo>? Modelo = null);

/// <summary>
/// Modelo de gols de um jogo de futebol pre-jogo (MercadosModelo ligado): calibrou (com quantos mercados emitidos e o
/// tier herdado do 1x2) ou o motivo de nao calibrar.
/// </summary>
public sealed record StatusModeloJogo(FixtureId Jogo, string Mandante, string Visitante, bool Calibrou, int Mercados,
    TierAncora? Tier, string? Motivo)
{
    public const string SemUmXDois = "sem 1x2 justo";
    public const string SemLinhaMeia = "sem linha .5";
}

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
/// Dupla chance e Empate anula: SEMPRE DERIVADOS das probabilidades JUSTAS do 1x2 (a referencia sem vig que ancorou o
/// 1x2, Shin nas casas; nunca a odd ofertada): 1X = p_casa + p_empate, 12 = p_casa + p_fora, X2 = p_empate + p_fora
/// (base soma-2); Empate anula = p_casa / (p_casa + p_fora). Margem da familia (= a do 1x2) e tier da ancora do 1x2;
/// min OddMinima. A DC nativa vira sanity-check (AncoraMercado.DesvioNativa) e fallback sem 1x2.
/// Futebol pre-jogo, com MercadosModelo: mercados de gols derivados do modelo Dixon-Coles calibrado no 1x2 + totais
/// (placar exato, total do time, sem sofrer gol, par/impar, gols exatos, faixa, margem, quais times marcam, 1o/ultimo
/// a marcar); Ambas marcam e Total .5 caem para o modelo quando so o varejo cotaria (1x2 sharp). Linhas principais
/// (LinhasTotaisPreJogo / LinhasHandicapPreJogo); "European Handicap" -> "hcp_europeu_{L}" (varejo Shin, placar);
/// com LiquidacaoExterna, mercados de tempo ("ML HT", "ML 2H", "Totals HT/2H", "Both Teams To Score HT",
/// "Half Time / Full Time" -> primeiro_tempo_*, segundo_tempo_*, intervalo_final), liquidados pelo grade.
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
/// teto opcional MaxIdadeOddPreJogoMinutos no pre-jogo / MaxIdadeOddAoVivoSegundos ao vivo, todas as selecoes com odd &gt; 1) -> IPrecificador (margem por familia e tier da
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
    public const string MercadoHandicapEuropeu = "European Handicap";
    public const string MercadoMLHT = "ML HT";
    public const string MercadoML2H = "ML 2H";
    public const string MercadoTotalsHT = "Totals HT";
    public const string MercadoTotals2H = "Totals 2H";
    public const string MercadoBttsHT = "Both Teams To Score HT";
    public const string MercadoHTFT = "Half Time / Full Time";
    public const string MercadoPrimeiroMarcar = "First Team To Score";
    public const string MercadoUltimoMarcar = "Last Team To Score";
    public const decimal LinhaAlvoTotalGols = 2.5m;
    public const int MaxPropsPorJogo = 30;

    /// <summary>
    /// Casas que nunca entram na referencia mesmo vindo no payload: "Bet365 (no latency)" e a mesma Bet365 por outro
    /// canal (contaria 2x na mediana).
    /// </summary>
    public static bool CasaIgnorada(string casa) => casa.Contains("(no latency)", StringComparison.OrdinalIgnoreCase);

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
        var modelo = new List<StatusModeloJogo>();
        var vistos = new HashSet<long>();

        foreach (var (e, liga) in eventos)
        {
            if (!vistos.Add(e.Id) || string.IsNullOrWhiteSpace(e.Home) || string.IsNullOrWhiteSpace(e.Away)) continue;
            if (e.Status is { } st && !string.Equals(st, "pending", StringComparison.OrdinalIgnoreCase)) continue;
            if (e.Date <= ctx.Agora) continue;

            var jogo = MapearJogo(e, liga);
            var antes = mercados.Count;
            MapearMercados(jogo, e, ctx, mercados, selecoes, precos, ancoras, statusModelo: modelo);
            if (mercados.Count > antes) jogos.Add(jogo);
        }
        var publicados = jogos.Select(j => j.Id).ToHashSet();
        return new LoteOddsApiIo(new LoteOdds(jogos, mercados, selecoes, precos), ancoras, modelo.Where(x => publicados.Contains(x.Jogo)).ToList());
    }

    /// <summary>Selecao de um mercado: id da casa, rotulo, campo do odds-api.io (+ campo alternativo).</summary>
    private sealed record Opcao(string Id, string Rotulo, string Campo, string? Alternativo = null)
    {
        public string CampoLay => "lay" + char.ToUpperInvariant(Campo[0]) + Campo[1..];
        public string CampoDepth => "depth" + char.ToUpperInvariant(Campo[0]) + Campo[1..];
        public string CampoDepthLay => "depthLay" + char.ToUpperInvariant(Campo[0]) + Campo[1..];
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
        bool aoVivo = false, (int Casa, int Fora)? placar = null, List<StatusModeloJogo>? statusModelo = null)
    {
        string m = jogo.Mandante, v = jogo.Visitante;
        var ancorasAntes = ancoras.Count;
        var tiposPublicados = new HashSet<string>(StringComparer.Ordinal);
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
                if (ctx.CasasInvalidas.Contains(casa) || CasaIgnorada(casa)) continue;
                var mk = lista?.FirstOrDefault(x => string.Equals(x.Name?.Trim(), nome, StringComparison.OrdinalIgnoreCase));
                if (mk?.Odds is not { Count: > 0 } || !Recente(mk.UpdatedAt, ctx, aoVivo)) continue;
                r.Add((casa, ComLinhaDoJogoInteiro(mk, porGols ? placar : null)));
            }
            return r;
        }

        // Referencia sem vig do mercado (null = sem cotacao valida: o mercado fica de fora).
        Referencia? Referenciar(Opcao[] opcoes, IEnumerable<(string Casa, OiMercado Mk, OiLinha Linha)> linhas, decimal alvo = 1m)
        {
            var cotacoes = linhas.Select(x => Cotacao(x.Casa, x.Mk, x.Linha, opcoes)).Where(c => c is not null).Cast<CotacaoCasa>().ToList();
            return ReferenciaSemVig.Escolher(cotacoes, o.Referencia, ctx.Niveis, alvo, ctx.Precificador.Metodo);
        }

        Referencia? Adicionar(string tipo, string nome, Opcao[] opcoes, IEnumerable<(string Casa, OiMercado Mk, OiLinha Linha)> linhas, decimal alvo = 1m)
        {
            if (Referenciar(opcoes, linhas, alvo) is not { } r) return null;
            Publicar(tipo, nome, opcoes, r);
            return r;
        }

        // Mercado + selecoes + precos (prob. justa -> precificador) + ancora.
        void Publicar(string tipo, string nome, Opcao[] opcoes, Referencia r, bool derivada = false, bool doModelo = false, decimal? desvio = null,
            bool daDc = false)
        {
            if (!tiposPublicados.Add(tipo)) return; // um tipo so por jogo (o 1o que publicou vence)
            var mercadoId = new MarketId($"{jogo.Id.Value}:{tipo}");
            var asOf = r.AtualizadoEm ?? ctx.Agora;
            var familia = FamiliasMercado.DoTipo(tipo, esporte);
            mercados.Add(new Market(mercadoId, jogo.Id, tipo, nome, PriceState.Open, AoVivo: aoVivo));
            for (var i = 0; i < opcoes.Length; i++)
            {
                var selecaoId = new SelectionId($"{mercadoId.Value}:{opcoes[i].Id}");
                selecoes.Add(new Selection(selecaoId, mercadoId, opcoes[i].Rotulo));
                // Prob. justa junto do preco: o Criar aposta calibra o modelo nela (o preco ja tem margem com inclinacao).
                precos.Add(new Price(selecaoId, ctx.Precificador.Ofertar(r.Probabilidades[i], familia, r.Tier),
                    PriceState.Open, asOf.ToUnixTimeSeconds(), asOf, Math.Round(r.Probabilidades[i], 6)));
            }
            ancoras.Add(new AncoraMercado(mercadoId, tipo, r.Nivel, r.Casas, familia, r.Tier, ctx.Precificador.Margem(familia, r.Tier),
                derivada, doModelo, desvio, daDc));
        }

        // Moneyline / 1 linha so (sem hdp): a 1a linha do mercado de cada casa.
        IEnumerable<(string, OiMercado, OiLinha)> Primeira(string nome)
            => DasCasas(nome).Select(x => (x.Casa, x.Mercado, x.Mercado.Odds![0]));

        var futebolPreJogo = !semEmpate && !aoVivo && esporte == Esportes.Futebol;
        var (tipoTotal, nomeTotal, unidade) = tenis ? ("total_games", "Total de games", " games")
            : semEmpate ? ("total_pontos", "Total de pontos", "") : ("total_gols", "Total de gols", "");
        var opTotal = (string l) => new Opcao[] { new("mais", $"Mais de {l}{unidade}", "over"), new("menos", $"Menos de {l}{unidade}", "under") };
        var totais = TodasAsLinhas(DasCasas(tenis ? MercadoTotalGames : MercadoTotals), opTotal("x"), ctx);

        Referencia? r1x2 = null;
        ParametrosModeloGols? modelo = null;
        if (semEmpate)
        {
            // Linha com draw num esporte sem empate: nao da para saber o que a casa paga no empate -> invalida.
            var ml = Primeira(MercadoML).Where(x => !x.Item3.Tem("draw"));
            Adicionar(tenis ? TheOddsApi.TheOddsApiMapeador.TipoVencedorTenis : "vencedor", "Vencedor",
                [new("casa", m, "home"), new("fora", v, "away")], ml);
        }
        else
        {
            Opcao[] op1x2 = [new("casa", m, "home"), new("empate", "Empate", "draw"), new("fora", v, "away")];
            r1x2 = Adicionar("1x2", "Resultado final", op1x2, Primeira(MercadoML));

            // Dupla chance e Empate anula: SEMPRE da distribuicao justa do 1x2 (ja de-vigada; Shin nas casas). A DC nativa
            // (home=1X, draw=12, away=X2; ou chaves "1X/12/X2") fica so como sanity-check (desvio na ancora/log); sem
            // 1x2, a nativa e o fallback.
            Opcao[] opDc = [new("1x", $"{m} ou empate", "home", "1X"), new("12", $"{m} ou {v}", "draw", "12"), new("x2", $"Empate ou {v}", "away", "X2")];
            var nativa = Referenciar(opDc, Primeira(MercadoDuplaChance), alvo: 2m);
            // Sem 1x2 valido, mas com DC nativa: o 1x2 sai da DC pela identidade (casa = 1 - X2, empate = 1X + X2 - 1,
            // fora = 1 - 1X), SEMPRE como varejo (o modelo que calibrar nele herda varejo). A DC nunca sai sozinha.
            if (r1x2 is null && nativa is not null && UmXDoisDaDuplaChance(nativa) is { } reconstruido)
            {
                r1x2 = reconstruido;
                Publicar("1x2", "Resultado final", op1x2, r1x2, daDc: true);
            }
            if (r1x2 is not null)
            {
                var dc = DuplaChanceDe1x2(r1x2);
                decimal? desvio = nativa is null ? null
                    : Enumerable.Range(0, 3).Max(i => Math.Abs(dc.Probabilidades[i] - nativa.Probabilidades[i]));
                Publicar("dupla_chance", "Dupla chance", opDc, dc, derivada: true, desvio: desvio);
                Publicar("empate_anula", "Empate anula", [new("casa", m, "home"), new("fora", v, "away")], EmpateAnulaDe1x2(r1x2), derivada: true);
            }

            // Modelo de gols (pre-jogo): calibrado no 1x2 justo + linhas .5 de total (as de referencia sharp, se houver).
            if (futebolPreJogo && o.MercadosModelo && r1x2 is not null)
                modelo = ModeloDoJogo(jogo.Id, r1x2, totais);

            // Ambas marcam: exchange liquido/mediana direto; caindo para o varejo com 1x2 sharp, vai para o modelo.
            Opcao[] opBtts = [new("sim", "Sim", "yes"), new("nao", "Não", "no")];
            var btts = Referenciar(opBtts, Primeira(MercadoAmbasMarcam));
            if (modelo is not null && r1x2!.Tier == TierAncora.Sharp && (btts is null || btts.Nivel == NivelReferencia.Unica))
                Publicar("ambas_marcam", "Ambas marcam", opBtts, DoModelo(r1x2, modelo, "ambas_marcam", opBtts), doModelo: true);
            else if (btts is not null)
                Publicar("ambas_marcam", "Ambas marcam", opBtts, btts);
        }

        // Totais por linha (hdp). Futebol pre-jogo: as linhas principais (LinhasTotaisPreJogo); senao as N com
        // referencia mais proximas do alvo (gols 2.5) ou da principal.
        var principaisTotais = futebolPreJogo ? OddsApiIoOpcoes.ListaDeLinhas(o.LinhasTotaisPreJogo) : [];
        foreach (var (linha, r) in principaisTotais.Count > 0
                     ? totais.Where(t => principaisTotais.Contains(t.Linha)).ToList()
                     : MaisProximas(totais, n, semEmpate ? null : LinhaAlvoTotalGols))
        {
            var l = Linha(linha);
            var meia = EMeia(linha);
            if (modelo is not null && meia && r1x2!.Tier == TierAncora.Sharp && r.Nivel == NivelReferencia.Unica)
                Publicar($"{tipoTotal}_{l}", $"{nomeTotal} {l}", opTotal(l), DoModelo(r1x2, modelo, $"{tipoTotal}_{l}", opTotal(l)), doModelo: true);
            else
                Publicar($"{tipoTotal}_{l}", $"{nomeTotal} {l}", opTotal(l), r);
        }

        // Handicap: hdp e a linha do MANDANTE (doc: "Handicaps are stated for the home side"). Futebol pre-jogo: as
        // linhas principais (LinhasHandicapPreJogo, sem quarto); senao as N mais equilibradas.
        var opHcp = (string lm, string lv) => tenis
            ? new Opcao[] { new("casa", $"{m} {lm} games", "home"), new("fora", $"{v} {lv} games", "away") }
            : new Opcao[] { new("casa", $"{m} {lm}", "home"), new("fora", $"{v} {lv}", "away") };
        var handicaps = TodasAsLinhas(DasCasas(tenis ? MercadoSpreadGames : MercadoSpread), opHcp("x", "x"), ctx);
        var principaisHcp = futebolPreJogo ? OddsApiIoOpcoes.ListaDeLinhas(o.LinhasHandicapPreJogo) : [];
        foreach (var (linha, r) in principaisHcp.Count > 0
                     ? handicaps.Where(h => principaisHcp.Contains(h.Linha)).ToList()
                     : MaisProximas(handicaps, n, null))
        {
            string lm = LinhaComSinal(linha), lv = LinhaComSinal(-linha);
            if (tenis)
                Publicar($"handicap_games_{lm}", $"Handicap de games ({m} {lm})", opHcp(lm, lv), r);
            else
                Publicar($"handicap_{lm}", $"Handicap ({m} {lm})", opHcp(lm, lv), r);
        }

        if (futebolPreJogo)
        {
            // Handicap europeu (3 vias, linha inteira do mandante): varejo Shin pela hierarquia; liquidado pelo placar.
            foreach (var (linha, grupo) in DasCasas(MercadoHandicapEuropeu)
                         .SelectMany(c => c.Mercado.Odds!.Where(x => x.LinhaHdp() is { } h && h == decimal.Truncate(h) && h != 0)
                             .Select(x => (c.Casa, Mk: c.Mercado, Linha: x)))
                         .GroupBy(x => x.Linha.LinhaHdp()!.Value).OrderBy(g => g.Key)
                         .Select(g => (g.Key, g.GroupBy(x => x.Casa).Select(cg => cg.First()).ToList())))
            {
                var lm = LinhaInteira(linha);
                Adicionar($"hcp_europeu_{lm}", $"Handicap europeu ({m} {lm})",
                    [new("casa", $"{m} ({lm})", "home"), new("empate", $"Empate ({lm})", "draw"), new("fora", $"{v} ({LinhaInteira(-linha)})", "away")], grupo);
            }

            if (modelo is not null)
            {
                PublicarModelo(r1x2!, modelo);
                if (o.MercadosTempoModelo) PublicarTempos(r1x2!, modelo);
            }
        }

        // Observabilidade: por jogo de futebol pre-jogo, se o modelo calibrou (e quantos mercados emitiu) ou por que nao.
        if (futebolPreJogo && o.MercadosModelo && statusModelo is not null)
            statusModelo.Add(modelo is not null
                ? new StatusModeloJogo(jogo.Id, m, v, true, ancoras.Skip(ancorasAntes).Count(a => a.DoModelo), r1x2!.Tier, null)
                : new StatusModeloJogo(jogo.Id, m, v, false, 0, null, r1x2 is null ? StatusModeloJogo.SemUmXDois : StatusModeloJogo.SemLinhaMeia));

        // Mercados do modelo de gols (pre-jogo, futebol): probabilidade = P(ganha)/(1 - P(devolve)) somando a matriz de
        // placares; mesma funcao (ModeloGols.DesfechoMercado) liquida pelo placar final. Ancora/tier = os do 1x2.
        void PublicarModelo(Referencia r, ParametrosModeloGols p)
        {
            void Pub(string tipo, string nome, Opcao[] ops) => Publicar(tipo, nome, ops, DoModelo(r, p, tipo, ops), doModelo: true);
            Opcao[] SimNao() => [new("sim", "Sim", ""), new("nao", "Não", "")];

            var placares = new List<Opcao>();
            for (var c = 0; c <= ModeloGols.MaxPlacarGrade; c++)
                for (var f = 0; f <= ModeloGols.MaxPlacarGrade; f++)
                    placares.Add(new($"{c}-{f}", $"{m} {c} x {f} {v}", ""));
            placares.Add(new(ModeloGols.OpcaoPlacarOutro, "Outro placar", ""));
            Pub("placar_exato", "Placar exato", [.. placares]);

            foreach (var linha in OddsApiIoOpcoes.ListaDeLinhas(o.LinhasTotalTime).Where(x => x > 0 && x * 2 == decimal.Truncate(x * 2)).Order())
            {
                var l = Linha(linha);
                Pub($"total_casa_{l}", $"Total de gols {m} {l}", [new("mais", $"Mais de {l}", ""), new("menos", $"Menos de {l}", "")]);
                Pub($"total_fora_{l}", $"Total de gols {v} {l}", [new("mais", $"Mais de {l}", ""), new("menos", $"Menos de {l}", "")]);
            }
            Pub("sem_sofrer_casa", $"{m} sem sofrer gol", SimNao());
            Pub("sem_sofrer_fora", $"{v} sem sofrer gol", SimNao());
            Pub("times_marcam", "Quais times marcam",
                [new("ambos", "Ambos", ""), new("so_casa", $"Só {m}", ""), new("so_fora", $"Só {v}", ""), new("nenhum", "Nenhum", "")]);
            Pub("par_impar", "Total de gols par ou ímpar", [new("par", "Par", ""), new("impar", "Ímpar", "")]);
            Pub("gols_exatos", "Número exato de gols", [.. ModeloGols.OpcoesGolsExatos.Select(g => new Opcao(g,
                g == "6+" ? "6 ou mais" : g == "1" ? "1 gol" : $"{g} gols", ""))]);
            Pub("faixa_gols", "Faixa de gols", [new("0-1", "0 ou 1 gol", ""), new("2-3", "2 ou 3 gols", ""), new("4+", "4 ou mais", "")]);
            Pub("margem_vitoria", "Margem de vitória", [.. ModeloGols.OpcoesMargemVitoria.Select(op => new Opcao(op, op switch
            {
                "empate" => "Empate",
                _ => $"{(op.StartsWith("casa", StringComparison.Ordinal) ? m : v)} por {op[(op.IndexOf('-') + 1)..]}",
            }, ""))]);

            // 1o/ultimo a marcar: o placar so decide 0-0 ou um time so marcando; o resto vai ao /settlements/grade.
            if (o.LiquidacaoExterna)
            {
                var (pc, pn, pf) = ModeloGols.PrimeiroAMarcar(ModeloGols.Matriz(p), p);
                var ref3 = r with { Probabilidades = [(decimal)pc, (decimal)pn, (decimal)pf] };
                Opcao[] op3 = [new("casa", m, ""), new("nenhum", "Nenhum gol", ""), new("fora", v, "")];
                Publicar("primeiro_marcar", "Primeiro time a marcar", op3, ref3, doModelo: true);
                Publicar("ultimo_marcar", "Último time a marcar", op3, ref3, doModelo: true);
            }
        }

        // Mercados de tempo e combinados pelo modelo (futebol pre-jogo): o modelo do jogo dividido em 1o/2o tempo, com a
        // fracao do 1o tempo calibrada nas linhas de "Totals HT" do feed (sem elas, ModeloTempos.FracaoPadrao). Liquidados
        // pelo placar de cada periodo (intervalo + final; ModeloTempos.Desfecho, a mesma funcao do preco). Os tipos que o
        // feed tambem cota (1x2 e total de cada tempo, ambas marcam no 1o tempo) usam o feed quando a referencia e sharp
        // (exchange liquido ou mediana); com uma casa so, o modelo. Ancora/tier = os do 1x2; margem da familia Tempo.
        void PublicarTempos(Referencia r, ParametrosModeloGols p)
        {
            var totaisHt = TodasAsLinhas(DasCasas(MercadoTotalsHT), opTotal("x"), ctx).Where(t => EMeia(t.Linha)).ToList();
            var totais2t = TodasAsLinhas(DasCasas(MercadoTotals2H), opTotal("x"), ctx).Where(t => EMeia(t.Linha)).ToList();
            var tempos = ModeloTemposDoJogo(p, totaisHt, o.FracaoGolsPrimeiroTempo);
            var mt = ModeloTempos.Matrizes(tempos);
            var matriz = ModeloGols.Matriz(p);

            Referencia DoTempo(string tipo, Opcao[] ops) => r with
            {
                Probabilidades = ops.Select(op => Math.Round((decimal)(ModeloTempos.Probabilidade(mt, tipo, op.Id) ?? 0), 9)).ToList(),
            };
            void Pub(string tipo, string nome, Opcao[] ops) => Publicar(tipo, nome, ops, DoTempo(tipo, ops), doModelo: true);
            // Feed sharp vence; senao o modelo.
            void PubOuFeed(string tipo, string nome, Opcao[] ops, Referencia? feed)
            {
                if (feed is not null && feed.Nivel != NivelReferencia.Unica) Publicar(tipo, nome, ops, feed);
                else Pub(tipo, nome, ops);
            }
            Opcao[] SimNao() => [new("sim", "Sim", "yes"), new("nao", "Não", "no")];
            Opcao[] Op1x2() => [new("casa", m, "home"), new("empate", "Empate", "draw"), new("fora", v, "away")];
            Opcao[] MaisMenos(string l) => [new("mais", $"Mais de {l}", "over"), new("menos", $"Menos de {l}", "under")];
            var linhasTempo = OddsApiIoOpcoes.ListaDeLinhas(o.LinhasTotaisTempo).Where(EMeia).Where(x => x > 0).Order().ToList();

            // 1o tempo
            PubOuFeed("primeiro_tempo_1x2", "Resultado do 1º tempo", Op1x2(), Referenciar(Op1x2(), Primeira(MercadoMLHT)));
            Pub("primeiro_tempo_dupla_chance", "Dupla chance do 1º tempo",
                [new("1x", $"{m} ou empate", ""), new("12", $"{m} ou {v}", ""), new("x2", $"Empate ou {v}", "")]);
            PubOuFeed("primeiro_tempo_ambas_marcam", "Ambas marcam no 1º tempo", SimNao(), Referenciar(SimNao(), Primeira(MercadoBttsHT)));
            foreach (var linha in linhasTempo)
            {
                var l = Linha(linha);
                PubOuFeed($"primeiro_tempo_total_{l}", $"Total de gols do 1º tempo {l}", MaisMenos(l),
                    totaisHt.FirstOrDefault(t => t.Linha == linha).Ref);
            }
            foreach (var linha in OddsApiIoOpcoes.ListaDeLinhas(o.LinhasTotalTimeTempo).Where(EMeia).Where(x => x > 0).Order())
            {
                var l = Linha(linha);
                Pub($"primeiro_tempo_total_casa_{l}", $"Total de gols {m} no 1º tempo {l}", MaisMenos(l));
                Pub($"primeiro_tempo_total_fora_{l}", $"Total de gols {v} no 1º tempo {l}", MaisMenos(l));
            }
            Pub("primeiro_tempo_par_impar", "Gols do 1º tempo par ou ímpar", [new("par", "Par", ""), new("impar", "Ímpar", "")]);
            // 1o a marcar no 1o tempo: com os dois marcando no 1o tempo a ordem decide (o grade nao tem esse mercado):
            // so com LiquidacaoExterna, como o 1o/ultimo a marcar do jogo (o resto vai ao gerente).
            if (o.LiquidacaoExterna)
                Pub(ModeloTempos.TipoPrimeiroMarcarPrimeiroTempo, "Primeiro time a marcar no 1º tempo",
                    [new("casa", m, ""), new("nenhum", "Nenhum gol no 1º tempo", ""), new("fora", v, "")]);

            // 2o tempo
            PubOuFeed("segundo_tempo_1x2", "Resultado do 2º tempo", Op1x2(), Referenciar(Op1x2(), Primeira(MercadoML2H)));
            foreach (var linha in linhasTempo)
            {
                var l = Linha(linha);
                PubOuFeed($"segundo_tempo_total_{l}", $"Total de gols do 2º tempo {l}", MaisMenos(l),
                    totais2t.FirstOrDefault(t => t.Linha == linha).Ref);
            }
            Pub("segundo_tempo_par_impar", "Gols do 2º tempo par ou ímpar", [new("par", "Par", ""), new("impar", "Ímpar", "")]);

            // Os dois tempos
            Pub("tempos_gol_em_ambos", "Gol nos dois tempos (mais de 0,5 em cada)", SimNao());
            Pub("tempos_casa_marca_ambos", $"{m} marca nos dois tempos", SimNao());
            Pub("tempos_fora_marca_ambos", $"{v} marca nos dois tempos", SimNao());
            foreach (var linha in OddsApiIoOpcoes.ListaDeLinhas(o.LinhasMenosAmbosTempos).Where(EMeia).Where(x => x > 0).Order())
            {
                var l = Linha(linha);
                Pub($"tempos_menos_{l}_ambos", $"Menos de {l} gols em cada tempo", SimNao());
            }
            Pub("tempos_mais_gols", "Tempo com mais gols",
                [new("primeiro", "1º tempo", ""), new("segundo", "2º tempo", ""), new("igual", "Igual", "")]);

            // 1x2 + total combinado: da distribuicao conjunta do placar final (nunca o produto das probabilidades).
            foreach (var linha in OddsApiIoOpcoes.ListaDeLinhas(o.LinhasResultadoTotal).Where(EMeia).Where(x => x > 0).Order())
            {
                var l = Linha(linha);
                var tipo = $"{ModeloGols.PrefixoResultadoTotal}{l}";
                Opcao[] ops = [.. ModeloGols.OpcoesResultadoTotal.Select(op =>
                {
                    var (res, lado) = (op[..op.IndexOf('_')], op[(op.IndexOf('_') + 1)..]);
                    var quem = res switch { "casa" => m, "fora" => v, _ => "Empate" };
                    return new Opcao(op, $"{quem} & {(lado == "mais" ? "Mais" : "Menos")} de {l}", "");
                })];
                Publicar(tipo, $"Resultado + total de gols {l}", ops, r with
                {
                    Probabilidades = ops.Select(op => Math.Round((decimal)(ModeloGols.ProbabilidadeMercado(matriz, tipo, op.Id) ?? 0), 9)).ToList(),
                }, doModelo: true);
            }
        }

        if (!o.LiquidacaoExterna) return;

        // Mercados de tempo (futebol pre-jogo): hierarquia (Betfair liquido = sharp; senao Bet365 varejo com Shin);
        // liquidados pelo /settlements/grade (o placar final nao diz o do intervalo).
        if (futebolPreJogo)
        {
            Opcao[] op1x2 = [new("casa", m, "home"), new("empate", "Empate", "draw"), new("fora", v, "away")];
            Adicionar("primeiro_tempo_1x2", "Resultado do 1º tempo", op1x2, Primeira(MercadoMLHT));
            Adicionar("segundo_tempo_1x2", "Resultado do 2º tempo", op1x2, Primeira(MercadoML2H));
            Adicionar("primeiro_tempo_ambas_marcam", "Ambas marcam no 1º tempo", [new("sim", "Sim", "yes"), new("nao", "Não", "no")], Primeira(MercadoBttsHT));
            foreach (var (prefixo, nome, mk) in new[] { ("primeiro_tempo_total", "Total de gols do 1º tempo", MercadoTotalsHT), ("segundo_tempo_total", "Total de gols do 2º tempo", MercadoTotals2H) })
                foreach (var (linha, r) in TodasAsLinhas(DasCasas(mk), opTotal("x"), ctx).Where(t => EMeia(t.Linha)))
                {
                    var l = Linha(linha);
                    Publicar($"{prefixo}_{l}", $"{nome} {l}", opTotal(l), r);
                }
            // Intervalo/final: 9 linhas rotuladas ("Home / Draw" ...), uma por resultado -> um mercado de 9 selecoes.
            var htft = IntervaloFinal(DasCasas(MercadoHTFT), m, v);
            if (htft.Opcoes.Length == 9 && htft.Linhas.Count > 0)
                Adicionar("intervalo_final", "Intervalo / final", htft.Opcoes, htft.Linhas);
        }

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
                foreach (var (linha, r) in MaisProximas(TodasAsLinhas(DasCasas(mTotal, porGols: false), opT("x"), ctx), n, null))
                {
                    var l = Linha(linha);
                    Publicar($"{prefixo}_total_{l}", $"Total de {nomeBase} {l}", opT(l), r);
                }
                var opH = (string lm, string lv) => new Opcao[] { new("casa", $"{m} {lm}", "home"), new("fora", $"{v} {lv}", "away") };
                foreach (var (linha, r) in MaisProximas(TodasAsLinhas(DasCasas(mSpread, porGols: false), opH("x", "x"), ctx), n, null))
                {
                    string lm = LinhaComSinal(linha), lv = LinhaComSinal(-linha);
                    Publicar($"{prefixo}_handicap_{lm}", $"Handicap de {nomeBase} ({m} {lm})", opH(lm, lv), r);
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

    /// <summary>Todas as linhas (hdp) de todas as casas que tem referencia sem vig, em ordem crescente.</summary>
    private static List<(decimal Linha, Referencia Ref)> TodasAsLinhas(
        List<(string Casa, OiMercado Mercado)> casas, Opcao[] opcoes, ContextoMapeamento ctx)
        => casas
            .SelectMany(c => c.Mercado.Odds!.Where(l => l.LinhaHdp() is not null).Select(l => (c.Casa, Mk: c.Mercado, Linha: l)))
            .GroupBy(x => x.Linha.LinhaHdp()!.Value)
            .Select(g => (Linha: g.Key, Ref: ReferenciaSemVig.Escolher(
                g.GroupBy(x => x.Casa).Select(cg => cg.First())
                    .Select(x => Cotacao(x.Casa, x.Mk, x.Linha, opcoes)).Where(c => c is not null).Cast<CotacaoCasa>().ToList(),
                ctx.Opcoes.Referencia, ctx.Niveis, metodo: ctx.Precificador.Metodo)))
            .Where(g => g.Ref is not null)
            .Select(g => (g.Linha, g.Ref!))
            .OrderBy(g => g.Linha)
            .ToList();

    /// <summary>As `n` linhas mais proximas do alvo ou, sem alvo, da mais equilibrada (prob. sem vig mais perto de 50%).</summary>
    private static List<(decimal Linha, Referencia Ref)> MaisProximas(List<(decimal Linha, Referencia Ref)> linhas, int n, decimal? alvo)
    {
        if (linhas.Count == 0) return [];
        var centro = alvo ?? linhas.OrderBy(g => Math.Abs(g.Ref.Probabilidades[0] - 0.5m)).ThenBy(g => Math.Abs(g.Linha)).First().Linha;
        return linhas.OrderBy(g => Math.Abs(g.Linha - centro)).ThenBy(g => g.Linha).Take(n).OrderBy(g => g.Linha).ToList();
    }

    /// <summary>Empate anula do 1x2 justo: casa = p_casa / (p_casa + p_fora), fora = p_fora / (p_casa + p_fora).</summary>
    /// <summary>
    /// 1x2 justo a partir da dupla chance justa [1X, 12, X2] (soma 2): casa = 1 - X2, empate = 1X + X2 - 1, fora = 1 - 1X.
    /// Tier varejo imposto. Null se a DC for incoerente (alguma probabilidade fora de (0,1)): nem 1x2 nem DC saem.
    /// </summary>
    public static Referencia? UmXDoisDaDuplaChance(Referencia dc)
    {
        var d = dc.Probabilidades;
        if (d.Count != 3) return null;
        decimal casa = 1m - d[2], empate = d[0] + d[2] - 1m, fora = 1m - d[0];
        if (casa <= 0m || empate <= 0m || fora <= 0m || casa >= 1m || empate >= 1m || fora >= 1m) return null;
        var soma = casa + empate + fora; // = 1 com a DC de soma 2; normaliza o arredondamento
        return dc with { Probabilidades = [casa / soma, empate / soma, fora / soma], TierForcado = TierAncora.Varejo };
    }

    public static Referencia EmpateAnulaDe1x2(Referencia r1x2)
    {
        var p = r1x2.Probabilidades;
        var semEmpate = p[0] + p[2];
        return r1x2 with { Probabilidades = semEmpate <= 0m ? [0.5m, 0.5m] : [p[0] / semEmpate, p[2] / semEmpate] };
    }

    /// <summary>Referencia com as probabilidades do modelo (ancora/tier/hora do 1x2).</summary>
    private static Referencia DoModelo(Referencia r1x2, ParametrosModeloGols p, string tipo, Opcao[] opcoes)
    {
        var matriz = ModeloGols.Matriz(p);
        return r1x2 with
        {
            Probabilidades = opcoes.Select(op => Math.Round((decimal)(ModeloGols.ProbabilidadeMercado(matriz, tipo, op.Id) ?? 0), 9)).ToList(),
        };
    }

    // Cache da calibracao (Nelder-Mead e caro): mesma entrada (jogo + probs justas) = mesmo modelo.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ParametrosModeloGols> Calibrados = new();

    /// <summary>
    /// Modelo do jogo calibrado no 1x2 justo + linhas .5 de total de gols (peso 1 na 2.5, 0.5 nas outras). Usa as linhas
    /// de referencia sharp (exchange/mediana) se houver alguma; senao as de varejo. Sem linha .5: null.
    /// </summary>
    public static ParametrosModeloGols? ModeloDoJogo(FixtureId jogo, Referencia r1x2, IReadOnlyList<(decimal Linha, Referencia Ref)> totais)
    {
        var meias = totais.Where(t => EMeia(t.Linha)).ToList();
        if (meias.Any(t => t.Ref.Nivel != NivelReferencia.Unica)) meias = meias.Where(t => t.Ref.Nivel != NivelReferencia.Unica).ToList();
        if (meias.Count == 0) return null;
        var linhas = meias.Select(t => new CalibracaoModeloGols.LinhaTotal((double)t.Linha, (double)t.Ref.Probabilidades[0], t.Linha == 2.5m ? 1.0 : 0.5)).ToList();
        var p = r1x2.Probabilidades;
        var chave = $"{jogo.Value}|{string.Join("|", p.Select(x => Math.Round(x, 6)))}|{string.Join("|", linhas.Select(l => $"{l.Linha}:{Math.Round(l.PMais, 6)}"))}";
        if (Calibrados.Count > 20000) Calibrados.Clear();
        return Calibrados.GetOrAdd(chave, _ => CalibracaoModeloGols.Calibrar((double)p[0], (double)p[1], (double)p[2], linhas));
    }

    /// <summary>
    /// Divisao do modelo do jogo em tempos: fracao do 1o tempo calibrada nas linhas .5 de total do 1o tempo do feed (peso 1
    /// na mais equilibrada, 0.5 nas outras; as de referencia sharp, se houver alguma). Sem linha: a fracao padrao configurada.
    /// </summary>
    public static ParametrosModeloTempos ModeloTemposDoJogo(ParametrosModeloGols jogo, IReadOnlyList<(decimal Linha, Referencia Ref)> totaisPrimeiroTempo,
        double fracaoPadrao = ModeloTempos.FracaoPadrao)
    {
        var meias = totaisPrimeiroTempo.Where(t => EMeia(t.Linha)).ToList();
        if (meias.Any(t => t.Ref.Nivel != NivelReferencia.Unica)) meias = meias.Where(t => t.Ref.Nivel != NivelReferencia.Unica).ToList();
        var principal = meias.OrderBy(t => Math.Abs(t.Ref.Probabilidades[0] - 0.5m)).Select(t => (decimal?)t.Linha).FirstOrDefault();
        var linhas = meias.Select(t => new ModeloTempos.LinhaTotalTempo((double)t.Linha, (double)t.Ref.Probabilidades[0], t.Linha == principal ? 1.0 : 0.5)).ToList();
        var (fracao, calibrou) = ModeloTempos.CalibrarFracao(jogo, linhas);
        if (!calibrou) fracao = Math.Clamp(fracaoPadrao, ModeloTempos.FracaoMinima, ModeloTempos.FracaoMaxima);
        return new ParametrosModeloTempos(jogo, fracao);
    }

    /// <summary>
    /// Intervalo/final: cada casa serve 9 linhas {label: "Home / Draw", odds}. Vira UM mercado de 9 opcoes (id
    /// "casa-empate" = casa no intervalo, empate no final), cada casa como uma "linha" com os 9 campos.
    /// </summary>
    private static (Opcao[] Opcoes, List<(string Casa, OiMercado Mk, OiLinha Linha)> Linhas) IntervaloFinal(
        List<(string Casa, OiMercado Mercado)> casas, string m, string v)
    {
        string[] lados = ["casa", "empate", "fora"];
        string[] ingles = ["home", "draw", "away"];
        var nomes = new Dictionary<string, string> { ["casa"] = m, ["empate"] = "Empate", ["fora"] = v };
        var opcoes = (from a in Enumerable.Range(0, 3) from b in Enumerable.Range(0, 3)
                      select new Opcao($"{lados[a]}-{lados[b]}", $"{nomes[lados[a]]} / {nomes[lados[b]]}", $"{ingles[a]}/{ingles[b]}")).ToArray();
        var linhas = new List<(string, OiMercado, OiLinha)>();
        foreach (var (casa, mk) in casas)
        {
            var campos = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in mk.Odds!)
            {
                var label = l.Texto("label")?.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
                if (label is null || l.Numero("odds") is not { } odd) continue;
                campos[label] = System.Text.Json.JsonSerializer.SerializeToElement(odd);
            }
            linhas.Add((casa, mk, new OiLinha { Campos = campos }));
        }
        return (opcoes, linhas);
    }

    /// <summary>Linha .5 (sem push nem quarto).</summary>
    private static bool EMeia(decimal linha) => linha * 2 == decimal.Truncate(linha * 2) && linha != decimal.Truncate(linha);

    private static string LinhaInteira(decimal linha) => linha > 0 ? $"+{linha:0}" : linha.ToString("0", CultureInfo.InvariantCulture);

    /// <summary>Cotacao de uma casa numa linha; null se faltar odd valida em alguma selecao.</summary>
    private static CotacaoCasa? Cotacao(string casa, OiMercado mk, OiLinha linha, Opcao[] opcoes)
    {
        var odds = new decimal[opcoes.Length];
        var lay = new decimal[opcoes.Length];
        var prof = new decimal[opcoes.Length];
        var profLay = new decimal[opcoes.Length];
        bool temLay = true, temProf = true, temProfLay = true;
        for (var i = 0; i < opcoes.Length; i++)
        {
            var op = opcoes[i];
            var odd = linha.Numero(op.Campo) ?? (op.Alternativo is { } alt ? linha.Numero(alt) : null);
            if (odd is not > 1m) return null;
            odds[i] = odd.Value;
            if (linha.Numero(op.CampoLay) is { } l) lay[i] = l; else temLay = false;
            if (linha.Numero(op.CampoDepth) is { } d) prof[i] = d; else temProf = false;
            if (linha.Numero(op.CampoDepthLay) is { } dl) profLay[i] = dl; else temProfLay = false;
        }
        return new CotacaoCasa(casa, odds, temLay ? lay : null, temProf ? prof : null, mk.UpdatedAt,
            temProfLay ? profLay : null, linha.Casado());
    }

    /// <summary>
    /// Preco vigente pela idade do updatedAt. Ao vivo: presente e nao mais velho que MaxIdadeOddAoVivoSegundos (corte
    /// curto). Pre-jogo: a presenca na resposta basta (updatedAt = ultima MUDANCA, nao confirmacao), salvo teto opcional
    /// MaxIdadeOddPreJogoMinutos &gt; 0.
    /// </summary>
    public static bool Recente(DateTimeOffset? atualizadoEm, ContextoMapeamento ctx, bool aoVivo = false)
    {
        if (aoVivo)
            return atualizadoEm is { } t && ctx.Agora - t <= TimeSpan.FromSeconds(Math.Max(10, ctx.Opcoes.MaxIdadeOddAoVivoSegundos));
        var teto = ctx.Opcoes.MaxIdadeOddPreJogoMinutos;
        return teto <= 0 || (atualizadoEm is { } u && ctx.Agora - u <= TimeSpan.FromMinutes(teto));
    }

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
