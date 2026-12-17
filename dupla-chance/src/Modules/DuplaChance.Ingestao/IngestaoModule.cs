using DuplaChance.Ingestao.ApiFootball;
using DuplaChance.Ingestao.Escudos;
using DuplaChance.Ingestao.OddsApiIo;
using DuplaChance.Ingestao.Precificacao;
using DuplaChance.Ingestao.TheOddsApi;
using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuplaChance.Ingestao;

public sealed class IngestaoModule : IModule
{
    public string Nome => "Ingestao";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<PriceBook>();
        // CLV: prob. justa de fechamento (ultimo preco pre-jogo) para a liquidacao gravar no bilhete.
        services.AddSingleton<FechamentoPriceBook>();
        services.AddSingleton<IFechamentoPort>(sp => sp.GetRequiredService<FechamentoPriceBook>());
        services.AddSingleton<ICapturaFechamentoPort>(sp => sp.GetRequiredService<FechamentoPriceBook>());
        // Cobertura do modelo de gols (feed real pre-jogo) para o relatorio de Precificacao.
        services.AddSingleton<DuplaChance.Ingestao.OddsApiIo.CoberturaModeloOddsApiIo>();
        services.AddSingleton<ICoberturaModeloPort>(sp => sp.GetRequiredService<DuplaChance.Ingestao.OddsApiIo.CoberturaModeloOddsApiIo>());
        // IAjusteOddsPort (fator global do admin) vem do BackOffice: sem ele a API nao sobe, de proposito.
        services.AddSingleton<PriceBookOddsPort>();
        services.AddSingleton<IOddsIngestionPort>(sp => sp.GetRequiredService<PriceBookOddsPort>());
        // Vitrine: ligas principais + Odds Turbinadas e aposta sugerida do jogo (combos same-game do modelo, a favor da
        // casa; o aceite honra a odd da oferta vigente).
        services.Configure<Vitrine.VitrineOpcoes>(config.GetSection(Vitrine.VitrineOpcoes.Secao));
        services.Configure<CacheBordaOpcoes>(config.GetSection(CacheBordaOpcoes.Secao));
        services.AddSingleton<Vitrine.MontadorTurbinadas>(sp => new Vitrine.MontadorTurbinadas(
            sp.GetRequiredService<PriceBook>(), sp.GetRequiredService<PriceBookOddsPort>(), sp.GetRequiredService<CriarApostaService>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOptions<Vitrine.VitrineOpcoes>>(), config, aquecer: true));
        services.AddSingleton<Vitrine.CatalogoVitrine>();
        services.AddSingleton<PrecosPublicados>();
        services.AddSingleton<ITurbinadasPort>(sp => sp.GetRequiredService<Vitrine.MontadorTurbinadas>());
        services.AddSingleton<ISugestaoJogoPort>(sp => sp.GetRequiredService<Vitrine.MontadorTurbinadas>());

        services.AddSingleton<FeedSimulado>();
        // Precificacao (prob. justa -> odd base por familia x tier da ancora): reutilizavel por qualquer fonte;
        // hoje so a odds-api.io usa. O fator global segue na oferta (PriceBookOddsPort).
        services.Configure<PrecificacaoOpcoes>(config.GetSection(PrecificacaoOpcoes.Secao));
        services.TryAddSingleton<IPrecificador, Precificador>();
        // Criar Aposta (same-game, futebol, pre-jogo): modelo de gols calibrado no book; qualquer fonte.
        services.Configure<CriarApostaOpcoes>(config.GetSection(CriarApostaOpcoes.Secao));
        services.AddSingleton<CriarApostaService>();
        services.AddSingleton<ICriarApostaPort>(sp => sp.GetRequiredService<CriarApostaService>());
        RegistrarFonte(services, config);

        services.AddSingleton<AtualizadorPrecos>();
        // Fim de jogo (IFonteResultado): o Orquestrador assina e liquida. Hoje so o encerrador do
        // simulador ao vivo publica; o adapter do feed real publica aqui quando entrar.
        services.AddSingleton<FonteResultados>();
        services.AddSingleton<IFonteResultado>(sp => sp.GetRequiredService<FonteResultados>());
        // Tempo real (SSE): o vigia sobe antes do seed e cria o barramento, que assina o book.
        services.Configure<TempoRealOpcoes>(config.GetSection(TempoRealOpcoes.Secao));
        services.AddSingleton<BarramentoPrecos>();
        services.AddHostedService<VigiaRelogioPrecos>();
        services.AddHostedService<SeedInicialPrecos>();
        // Depois do seed (os IHostedService sobem em ordem): monta os caches da vitrine antes de a porta abrir e os
        // refaz a cada ciclo do feed. Nenhuma request de usuario constroi cache.
        services.AddHostedService<Vitrine.AquecimentoVitrine>();

        RegistrarEscudos(services, config);
    }

    /// <summary>
    /// Escudos sob demanda: GET /api/escudos/{chave} -> cache (EscudosDbContext) -> origem
    /// (IFonteEscudo; padrao TheSportsDB). Trocar de origem = registrar outro IFonteEscudo.
    /// </summary>
    private static void RegistrarEscudos(IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<EscudosDbContext>(o =>
        {
            // Dev sem Postgres: em memoria, perdido ao reiniciar (mesmo padrao dos outros modulos).
            if (config.GetValue<bool>("Banco:EmMemoria"))
                o.UseInMemoryDatabase("escudos");
            else
                o.UseNpgsql(config.GetConnectionString("Postgres"));
        });
        services.Configure<EscudosOpcoes>(config.GetSection(EscudosOpcoes.Secao));
        services.Configure<FeedTenisOpcoes>(config.GetSection(FeedTenisOpcoes.Secao));
        services.Configure<TheSportsDbOpcoes>(config.GetSection(TheSportsDbOpcoes.Secao));
        services.AddHttpClient(TheSportsDbFonteEscudo.NomeHttpClient, (sp, http) =>
        {
            http.Timeout = TimeSpan.FromSeconds(Math.Max(1, sp.GetRequiredService<IOptions<TheSportsDbOpcoes>>().Value.TimeoutSegundos));
            http.DefaultRequestHeaders.UserAgent.ParseAdd(TheSportsDbFonteEscudo.UserAgent);
        });
        services.AddSingleton<TheSportsDbFonteEscudo>();
        services.AddSingleton<IFonteEscudo>(sp => sp.GetRequiredService<TheSportsDbFonteEscudo>());
        services.AddSingleton<IFonteEscudoLiga>(sp => sp.GetRequiredService<TheSportsDbFonteEscudo>());
        // Gate dos badges de liga: o mapa da The Odds API (vale com qualquer Feed:Fonte; slug fora dele = 404).
        services.AddSingleton<ICatalogoLigas, CatalogoLigasTheOddsApi>();
        services.AddSingleton<TravasEscudo>();
        services.AddSingleton<ICatalogoTimes>(sp => new CatalogoTimesDoBook(
            sp.GetRequiredService<PriceBook>(), sp.GetRequiredService<TheSportsDbFonteEscudo>().Overrides.Keys));
        services.AddScoped<CacheEscudos>();
        // Zero 404 de escudo no navegador: so URL de escudo conhecido sai na API; o resto e resolvido em segundo plano.
        services.AddSingleton<EscudosConhecidos>();
        services.AddHostedService<PreAquecimentoEscudos>();
    }

    public const string FonteSimulado = "simulado";
    public const string FonteApiFootball = "apifootball";
    public const string FonteTheOddsApi = "theoddsapi";
    public const string FonteOddsApiIo = "oddsapiio";

    /// <summary>
    /// Feed:Fonte = simulado (padrao) | apifootball | theoddsapi | oddsapiio. Com uma fonte real: cliente HTTP, fonte real com
    /// fallback para o simulado e o job periodico (o unico que chama o provedor depois do seed).
    /// Sem chave, a fonte real nem chama a API: cai no simulado com log.
    /// </summary>
    private static void RegistrarFonte(IServiceCollection services, IConfiguration config)
    {
        var fonte = (config["Feed:Fonte"] ?? FonteSimulado).Trim().ToLowerInvariant();
        switch (fonte)
        {
            case "" or FonteSimulado:
                services.AddSingleton<IOddsFeedSource>(sp => sp.GetRequiredService<FeedSimulado>());
                // Ao vivo simulado: SO aqui, no ramo do feed simulado. Com feed real o SimuladorAoVivo nem
                // e registrado, entao nunca escreve no book junto com dado real. Feed:SimularAoVivo
                // (true no appsettings.Development) desliga mesmo no simulado.
                if (config.GetValue("Feed:SimularAoVivo", false))
                {
                    services.Configure<SimuladorAoVivoOpcoes>(config.GetSection(SimuladorAoVivoOpcoes.Secao));
                    services.AddHostedService<SimuladorAoVivo>();
                }
                return;

            case FonteApiFootball:
                services.Configure<ApiFootballOpcoes>(config.GetSection(ApiFootballOpcoes.Secao));
                services.AddHttpClient(ApiFootballClient.NomeHttpClient, (sp, http) =>
                    http.Timeout = TimeSpan.FromSeconds(Math.Max(1, sp.GetRequiredService<IOptions<ApiFootballOpcoes>>().Value.TimeoutSegundos)));
                services.AddSingleton<ApiFootballClient>();
                services.AddSingleton<ApiFootballFeedSource>();
                RegistrarFonteReal<ApiFootballFeedSource>(services, config);
                return;

            case FonteTheOddsApi:
                services.Configure<TheOddsApiOpcoes>(config.GetSection(TheOddsApiOpcoes.Secao));
                services.AddHttpClient(TheOddsApiClient.NomeHttpClient, (sp, http) =>
                        http.Timeout = TimeSpan.FromSeconds(Math.Max(1, sp.GetRequiredService<IOptions<TheOddsApiOpcoes>>().Value.TimeoutSegundos)))
                    // A chave vai na query (apiKey): sem os loggers do IHttpClientFactory, que logam a URL inteira.
                    .RemoveAllLoggers();
                services.AddSingleton<TheOddsApiClient>();
                services.AddSingleton<TheOddsApiFeedSource>();
                RegistrarFonteReal<TheOddsApiFeedSource>(services, config);
                return;

            case FonteOddsApiIo:
                services.Configure<OddsApiIoOpcoes>(config.GetSection(OddsApiIoOpcoes.Secao));
                services.Configure<FeedTenisOpcoes>(config.GetSection(FeedTenisOpcoes.Secao));
                services.AddHttpClient(OddsApiIoClient.NomeHttpClient, (sp, http) =>
                        http.Timeout = TimeSpan.FromSeconds(Math.Max(1, sp.GetRequiredService<IOptions<OddsApiIoOpcoes>>().Value.TimeoutSegundos)))
                    // Respostas sempre gzip (doc do odds-api.io).
                    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                    {
                        AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
                    })
                    // A chave vai na query (apiKey): sem os loggers do IHttpClientFactory, que logam a URL inteira.
                    .RemoveAllLoggers();
                services.AddSingleton(sp => new OddsApiIoClient(
                    sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IOptions<OddsApiIoOpcoes>>(),
                    sp.GetRequiredService<TimeProvider>()));
                services.AddSingleton<OddsApiIoFeedSource>();
                services.AddSingleton<DiagnosticoOddsApiIo>();
                // Polling pre-jogo proprio (cota por hora, nao por mes): Feed:OddsApiIo:IntervaloPreJogo, minimo 1 min.
                var opcoesOi = config.GetSection(OddsApiIoOpcoes.Secao).Get<OddsApiIoOpcoes>() ?? new OddsApiIoOpcoes();
                // Ao vivo (Fase 2): Feed:OddsApiIo:WebSocket=true -> UMA conexao WS (OddsApiIoAoVivo). O simulador ao
                // vivo nunca e registrado aqui (so no ramo simulado): os jogos ao vivo sao reais.
                if (opcoesOi.WebSocket)
                {
                    services.AddSingleton(sp =>
                    {
                        var proc = new ProcessadorAoVivo(
                            sp.GetRequiredService<PriceBook>(), sp.GetRequiredService<FonteResultados>(), sp.GetRequiredService<IPrecificador>(),
                            sp.GetRequiredService<IOptions<OddsApiIoOpcoes>>().Value, sp.GetRequiredService<TimeProvider>(),
                            sp.GetRequiredService<ILoggerFactory>().CreateLogger<ProcessadorAoVivo>());
                        // Placar/relogio/status vao para o SSE (evento "aovivo"), junto com as odds do book.
                        proc.EstadoMudou += sp.GetRequiredService<BarramentoPrecos>().PublicarAoVivo;
                        return proc;
                    });
                    services.AddSingleton<IEstadoAoVivo>(sp => sp.GetRequiredService<ProcessadorAoVivo>());
                    services.AddSingleton<Func<IConexaoWs>>(_ => () => new ConexaoWsCliente());
                    services.AddHostedService(sp => new OddsApiIoAoVivo(
                        sp.GetRequiredService<OddsApiIoClient>(), sp.GetRequiredService<ProcessadorAoVivo>(),
                        sp.GetRequiredService<Func<IConexaoWs>>(), sp.GetRequiredService<IOptions<OddsApiIoOpcoes>>(),
                        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<OddsApiIoAoVivo>>(),
                        sp.GetRequiredService<IOptions<FeedTenisOpcoes>>()));
                }
                // Cauda longa (escanteios/cartoes/props) liquidada pelo POST /settlements/grade (job LiquidacaoExterna do
                // Orquestrador). Feed:OddsApiIo:LiquidacaoExterna (padrao true); false = esses mercados nem sao ofertados.
                if (opcoesOi.LiquidacaoExterna)
                    services.AddSingleton<ILiquidacaoExternaPort, LiquidacaoExternaOddsApiIo>();
                RegistrarFonteReal<OddsApiIoFeedSource>(services, config, opcoesOi.IntervaloPreJogo, TimeSpan.FromMinutes(1));
                return;

            default:
                throw new InvalidOperationException(
                    $"Feed:Fonte '{config["Feed:Fonte"]}' invalida. Use '{FonteSimulado}', '{FonteApiFootball}', '{FonteTheOddsApi}' ou '{FonteOddsApiIo}'.");
        }
    }

    /// <summary>Fonte real embrulhada no fallback para o simulado (Feed:FallbackSimulado) + o job periodico.</summary>
    private static void RegistrarFonteReal<TFonte>(
        IServiceCollection services, IConfiguration config, TimeSpan? intervalo = null, TimeSpan? minimo = null)
        where TFonte : class, IOddsFeedSource
    {
        services.AddSingleton<IOddsFeedSource>(sp => new FonteOddsComFallback(
            sp.GetRequiredService<TFonte>(),
            sp.GetRequiredService<FeedSimulado>(),
            config.GetValue("Feed:FallbackSimulado", true),
            sp.GetRequiredService<ILogger<FonteOddsComFallback>>()));
        services.AddHostedService(sp => new AtualizacaoPeriodicaPrecos(
            sp.GetRequiredService<AtualizadorPrecos>(),
            intervalo ?? config.GetValue("Feed:IntervaloAtualizacao", AtualizacaoPeriodicaPrecos.Padrao),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AtualizacaoPeriodicaPrecos>>(),
            minimo));
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/ingestao/status", (PriceBook book, AtualizadorPrecos atualizador, IServiceProvider sp) =>
        {
            var (jogos, mercados, precos) = book.Contagem();
            // So com a fonte respectiva ativa; a cota vem dos headers da ultima chamada (nao chama a API).
            var cota = sp.GetService<ApiFootballClient>()?.CotaAtual;
            var cotaTheOddsApi = sp.GetService<TheOddsApiClient>()?.CotaAtual;
            var cotaOddsApiIo = sp.GetService<OddsApiIoClient>()?.CotaAtual;
            return Results.Ok(new
            {
                modulo = "Ingestao",
                fonte = atualizador.Fonte,
                jogos,
                mercados,
                precos,
                ultimaAtualizacao = book.UltimaAtualizacao,
                cotaApiFootball = cota,
                cotaTheOddsApi,
                cotaOddsApiIo,
            });
        }).WithTags("Ingestao");

        // Publico (vitrine do site): visitante ve jogos e odds sem login. So leitura do book; apostar,
        // saldo e conta continuam exigindo token.
        // Odd servida = odd ofertada (PriceBookOddsPort.Ofertar, com o fator global), a mesma que a aceitacao confere.
        // Criar Aposta: cotacao da combinacao (publica, como a vitrine). A aceitacao cota de novo e confere a odd.
        endpoints.MapPost("/api/ingestao/criar-aposta/cotar",
            Results<Ok<CotacaoCriarApostaResposta>, UnprocessableEntity<CotacaoCriarApostaResposta>> (CotarCriarApostaRequest req, ICriarApostaPort criar) =>
            {
                var r = criar.Cotar((req.Selecoes ?? []).Select(s => new SelectionId(s)).ToList());
                var corpo = CotacaoCriarApostaResposta.De(r);
                return r.Cotacao is null ? TypedResults.UnprocessableEntity(corpo) : TypedResults.Ok(corpo);
            }).WithTags("Ingestao");

        // Filtros opcionais (aditivos; sem nenhum = o board inteiro, como antes): esporte, liga (id do catalogo), jogo
        // (repetivel), destaque (os jogos em destaque do esporte, regra do CatalogoVitrine), limite/offset (paginacao).
        endpoints.MapGet("/api/ingestao/precos", Ok<List<PrecosJogoResposta>> (HttpContext http, PrecosPublicados publicados, Vitrine.CatalogoVitrine catalogo, IServiceProvider sp,
            string? esporte, string? liga, [Microsoft.AspNetCore.Mvc.FromQuery] string[]? jogo, bool? destaque, int? limite, int? offset, bool? aoVivo) =>
        {
            // Lista pronta do ciclo (sem copiar o book por request); aqui so filtra, pagina e poe o ao vivo.
            IEnumerable<PrecosPublicados.JogoPublicado> jogos = publicados.Jogos();
            if (jogo is { Length: > 0 })
            {
                var ids = jogo.SelectMany(x => x.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToHashSet(StringComparer.Ordinal);
                jogos = jogos.Where(j => ids.Contains(j.Id.Value));
            }
            if (!string.IsNullOrWhiteSpace(esporte)) jogos = jogos.Where(j => j.Esporte == esporte);
            if (!string.IsNullOrWhiteSpace(liga)) jogos = jogos.Where(j => j.LigaId == liga);
            // aoVivo=true: so os jogos em andamento (pagina "Ao vivo").
            if (aoVivo == true)
                jogos = jogos.Where(j => j.Resposta.Status is nameof(FixtureStatus.Live) or nameof(FixtureStatus.Suspended));
            if (destaque == true)
            {
                var ids = catalogo.Destaque(string.IsNullOrWhiteSpace(esporte) ? Esportes.Futebol : esporte, Math.Clamp(limite ?? 6, 1, 50)).ToHashSet();
                jogos = jogos.Where(j => ids.Contains(j.Id));
            }
            if (offset is > 0) jogos = jogos.Skip(offset.Value);
            if (limite is > 0) jogos = jogos.Take(Math.Min(limite.Value, 1000));
            // Ao vivo real (odds-api.io WS): placar e relogio; null sem o WebSocket ou fora do ao vivo. Muda fora do
            // ciclo do book: entra por request, so nos jogos da resposta.
            var estado = sp.GetService<IEstadoAoVivo>();
            var lista = jogos.Select(j =>
                estado?.Obter(j.Id) is { } av
                    ? j.Resposta with { AoVivo = new AoVivoResposta(av.PlacarCasa, av.PlacarFora, av.Minuto, av.SegundosJogados, av.RelogioRodando, av.Suspenso) }
                    : j.Resposta).ToList();
            // Jogo ao vivo na resposta: nada de cache de borda (odds mudam a cada lance). So pre-jogo vai para a CDN.
            if (lista.Any(j => j.AoVivo is not null || j.Status is nameof(FixtureStatus.Live) or nameof(FixtureStatus.Suspended)))
                CacheBorda.NaoGuardar(http);
            return TypedResults.Ok(lista);
        })
            .CacheavelNaBorda()
            .AllowAnonymous()
            .WithTags("Ingestao");

        // Vitrine (publico): whitelist das ligas principais (o front mostra so as que tem jogo) e as Odds Turbinadas
        // vigentes, montadas por regra sobre o book. O aceite honra a odd turbinada pelo id da oferta.
        endpoints.MapGet("/api/vitrine", Ok<VitrineResposta> (IOptions<Vitrine.VitrineOpcoes> opcoes, ITurbinadasPort turbinadas, PriceBook book) =>
            TypedResults.Ok(new VitrineResposta(opcoes.Value.LigasEfetivas(), turbinadas.Vigentes().Select(o => RespostaOferta(o, book)).ToList())))
            .CacheavelNaBorda()
            .AllowAnonymous()
            .WithTags("Vitrine");

        // Catalogo da vitrine (publico), por ciclo do book: menu de esportes, landing por esporte, ligas e busca.
        endpoints.MapGet("/api/vitrine/esportes", Ok<List<EsporteResposta>> (Vitrine.CatalogoVitrine catalogo) =>
                TypedResults.Ok(catalogo.Contagens().Select(c => new EsporteResposta(c.Key, c.Value, catalogo.AoVivo(c.Key))).ToList()))
            .CacheavelNaBorda()
            .AllowAnonymous()
            .WithTags("Vitrine");

        endpoints.MapGet("/api/vitrine/esporte/{esporte}", Results<Ok<LandingEsporteResposta>, NotFound> (string esporte, Vitrine.CatalogoVitrine catalogo, ITurbinadasPort turbinadas, PriceBook book, EscudosConhecidos escudos) =>
            {
                var contagens = catalogo.Contagens();
                if (!contagens.TryGetValue(esporte, out var quantidade)) return TypedResults.NotFound();
                return TypedResults.Ok(new LandingEsporteResposta(esporte, quantidade,
                    catalogo.LigasPopulares(esporte).Select(l => Liga(l, escudos)).ToList(),
                    esporte == Esportes.Futebol ? turbinadas.Vigentes().Select(o => RespostaOferta(o, book)).ToList() : [],
                    catalogo.Destaque(esporte).Select(j => j.Value).ToList(),
                    catalogo.AoVivo(esporte)));
            })
            .CacheavelNaBorda()
            .AllowAnonymous()
            .WithTags("Vitrine");

        endpoints.MapGet("/api/vitrine/ligas", Ok<List<LigaResposta>> (Vitrine.CatalogoVitrine catalogo, EscudosConhecidos escudos, string? esporte) =>
                TypedResults.Ok(catalogo.Ligas(string.IsNullOrWhiteSpace(esporte) ? Esportes.Futebol : esporte).Select(l => Liga(l, escudos)).ToList()))
            .CacheavelNaBorda()
            .AllowAnonymous()
            .WithTags("Vitrine");

        endpoints.MapGet("/api/vitrine/busca", Ok<List<ResultadoBuscaResposta>> (Vitrine.CatalogoVitrine catalogo, string? q, int? limite) =>
                TypedResults.Ok(catalogo.Buscar(q, limite ?? 20).Select(r => new ResultadoBuscaResposta(r.Tipo, r.Id, r.Titulo, r.Subtitulo, r.Inicio, r.Esporte)).ToList()))
            .CacheavelNaBorda()
            .AllowAnonymous()
            .WithTags("Vitrine");

        // Aposta sugerida do jogo (publico): combo same-game long-shot do modelo, no preco normal do Criar aposta (sem boost).
        // 204 = sem sugestao (fora do futebol pre-jogo, sem modelo ou sem combo na faixa).
        endpoints.MapGet("/api/vitrine/jogos/{jogo}/sugerida", Results<Ok<OfertaTurbinadaResposta>, NoContent> (string jogo, ISugestaoJogoPort sugestoes, PriceBook book) =>
                sugestoes.Sugerida(new FixtureId(jogo)) is { } o ? TypedResults.Ok(RespostaOferta(o, book)) : TypedResults.NoContent())
            .CacheavelNaBorda()
            .AllowAnonymous()
            .WithTags("Vitrine");

        // Tempo real (publico, como o precos): um evento SSE por mudanca de odd/estado/mercado. O fetch de
        // /api/ingestao/precos continua sendo a carga inicial e o fallback. Fora do OpenAPI (nao e JSON).
        endpoints.MapGet("/api/ingestao/precos/stream", StreamPrecos.Servir)
            .AllowAnonymous()
            .ExcludeFromDescription();

        // Badge de liga: mesma esteira (cache "liga:{slug}" -> TheSportsDB). So as ligas do mapa; resto 404.
        // Rota literal "liga/" vence o {chave} de time; um time nunca gera chave com barra.
        endpoints.MapGet("/api/escudos/liga/{slug}", async (
            string slug, CacheEscudos cache, IOptions<EscudosOpcoes> opcoes, HttpContext http, CancellationToken ct) =>
            ServirEscudo(await cache.ObterLigaAsync(slug, ct), opcoes.Value, http))
            .AllowAnonymous()
            .ExcludeFromDescription();

        // Publico (o <img> do site nao manda token). So times do book/override; resto 404 sem tocar a origem.
        endpoints.MapGet("/api/escudos/{chave}", async (
            string chave, CacheEscudos cache, IOptions<EscudosOpcoes> opcoes, HttpContext http, CancellationToken ct) =>
            ServirEscudo(await cache.ObterAsync(chave, ct), opcoes.Value, http))
            .AllowAnonymous()
            .ExcludeFromDescription(); // imagem, nao JSON: fora do OpenAPI/schema.d.ts

        // Diagnostico do odds-api.io (so gestao; 404 sem Feed:Fonte=oddsapiio ou sem chave): ligas casadas/sem par
        // e cobertura REAL por casa/mercado numa amostra. Observabilidade: nao mexe no preco.
        endpoints.MapGet("/api/backoffice/oddsapiio/diagnostico", async Task<IResult> (IServiceProvider sp, int? amostra, CancellationToken ct) =>
            {
                if (sp.GetService<DiagnosticoOddsApiIo>() is not { Disponivel: true } diagnostico)
                    return Results.NotFound(new { erro = "odds-api.io inativa: requer Feed:Fonte=oddsapiio e Feed:OddsApiIo:ApiKey" });
                return Results.Ok(await diagnostico.ExecutarAsync(amostra ?? 10, ct));
            })
            .RequireAuthorization(new AuthorizeAttribute { Roles = Perfis.Gestao })
            .WithTags("BackOffice");

        // So em Development (gestao): refazer a carga de precos a mao. Em producao quem atualiza e o JOB
        // (AtualizacaoPeriodicaPrecos, com Feed:Fonte=apifootball|theoddsapi); nao ha endpoint. Cada chamada
        // aqui com a fonte real gasta cota do provedor.
        var ambiente = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
        if (ambiente.IsDevelopment())
        {
            endpoints.MapPost("/api/ingestao/atualizar", async (AtualizadorPrecos atualizador, CancellationToken ct)
                => Results.Ok(await atualizador.AtualizarPrecosAsync(ct)))
                .RequireAuthorization(new AuthorizeAttribute { Roles = Perfis.Gestao })
                .WithTags("Ingestao");

            // So em Development: simula uma mudanca no book (odd de uma selecao e/ou mercado suspenso/aberto),
            // para ver o SSE funcionando com o feed simulado, que e estatico. Entra como um lote comum (versao
            // + 1), entao vale para display e aceite; a proxima carga do feed reabre o mercado.
            endpoints.MapPost("/api/ingestao/simular", Results<Ok, NotFound, BadRequest<string>> (
                SimularMudancaRequest req, PriceBook book, TimeProvider relogio) =>
            {
                if (req.Odd is null && req.MercadoAberto is null)
                    return TypedResults.BadRequest("informe odd e/ou mercadoAberto");
                if (req.Odd is <= 1m)
                    return TypedResults.BadRequest("odd deve ser maior que 1");

                var mercado = book.Listar().SelectMany(j => j.Mercados).FirstOrDefault(m =>
                    m.Mercado.Id.Value == req.Mercado || m.Selecoes.Any(x => x.Selecao.Id.Value == req.Selecao));
                if (mercado is null)
                    return TypedResults.NotFound();

                var agora = relogio.GetUtcNow();
                var mercados = new List<Market>();
                var precos = new List<Price>();
                if (req.MercadoAberto is { } aberto)
                    mercados.Add(mercado.Mercado with { Estado = aberto ? PriceState.Open : PriceState.Suspended });
                if (req.Odd is { } odd)
                {
                    if (mercado.Selecoes.FirstOrDefault(x => x.Selecao.Id.Value == req.Selecao) is not { } sel)
                        return TypedResults.BadRequest("odd exige a selecao");
                    precos.Add(new Price(sel.Selecao.Id, odd, PriceState.Open, (sel.Preco?.Version ?? 0) + 1, agora));
                }
                book.Atualizar(new LoteOdds([], mercados, [], precos), agora);
                return TypedResults.Ok();
            })
                .RequireAuthorization(new AuthorizeAttribute { Roles = Perfis.Gestao })
                .WithTags("Ingestao");

            // Fim de jogo a mao (dev): marca o jogo encerrado no book, tira da lista e publica o JogoEncerrado
            // na fonte de resultados, como o encerrador do simulador (ou o feed real) faz. Para testar a
            // liquidacao com o placar que quiser (ex.: 1-0 num handicap -0.75 = meio ganho).
            endpoints.MapPost("/api/ingestao/encerrar", Results<Ok, BadRequest<string>> (
                EncerrarJogoRequest req, PriceBook book, FonteResultados resultados, TimeProvider relogio) =>
            {
                if (string.IsNullOrWhiteSpace(req.Jogo) || req.PlacarCasa < 0 || req.PlacarFora < 0)
                    return TypedResults.BadRequest("informe jogo e placar (nao negativo)");
                var status = StatusEncerramento.Encerrado;
                if (req.Status is { Length: > 0 } texto && (!Enum.TryParse(texto, ignoreCase: true, out status) || !Enum.IsDefined(status)))
                    return TypedResults.BadRequest("status invalido (use Encerrado, Cancelado, Abandonado ou Desistencia)");

                var jogo = new FixtureId(req.Jogo);
                var noBook = book.Listar().FirstOrDefault(j => j.Jogo.Id == jogo);
                // Desistencia: so tenis, com quem AVANCA (casa/fora); sets = os completos ate a desistencia.
                var avanca = req.VencedorDesistencia?.Trim().ToLowerInvariant();
                if (status == StatusEncerramento.Desistencia)
                {
                    if (avanca is not ("casa" or "fora"))
                        return TypedResults.BadRequest("desistencia: informe vencedorDesistencia (casa ou fora: quem avanca)");
                    if (noBook is not null && Esportes.DoJogo(noBook.Jogo) != Esportes.Tenis)
                        return TypedResults.BadRequest("desistencia so existe no tenis");
                }
                else if (avanca is not null)
                    return TypedResults.BadRequest("vencedorDesistencia so vale com status Desistencia");

                var agora = relogio.GetUtcNow();
                if (noBook is not null)
                {
                    book.Atualizar(new LoteOdds([noBook.Jogo with
                    {
                        Status = status == StatusEncerramento.Encerrado ? FixtureStatus.Finished : FixtureStatus.Abandoned,
                    }], [], [], []), agora);
                }
                book.RemoverJogo(jogo); // marca encerrado mesmo fora do book: o feed nao o traz de volta
                resultados.Publicar(new JogoEncerrado(jogo, req.PlacarCasa, req.PlacarFora, status,
                    req.MercadosAnulados?.Select(m => new MarketId(m)).ToList(), agora, req.SetsCasa, req.SetsFora, avanca));
                return TypedResults.Ok();
            })
                .RequireAuthorization(new AuthorizeAttribute { Roles = Perfis.Gestao })
                .WithTags("Ingestao");
        }
    }

    private static IResult ServirEscudo(EscudoServido? escudo, EscudosOpcoes opcoes, HttpContext http)
    {
        if (escudo is null)
        {
            // Curto: se a origem estava fora, o navegador tenta de novo em alguns minutos.
            http.Response.Headers.CacheControl = "public, max-age=300";
            return Results.NotFound();
        }
        // s-maxage: a CDN (proxy de escudos do front) guarda tambem, perto do usuario.
        http.Response.Headers.CacheControl = $"public, max-age={opcoes.MaxAgeSegundos}, s-maxage={opcoes.MaxAgeSegundos}";
        // Com ETag, o If-None-Match do navegador recebe 304 sem corpo.
        return Results.File(escudo.Bytes, escudo.ContentType, entityTag: EntityTagHeaderValue.Parse(escudo.ETag));
    }

    // So badge CONHECIDO vai para o front (sem 404 no navegador).
    private static LigaResposta Liga(Vitrine.LigaDoCatalogo l, EscudosConhecidos escudos)
        => new(l.Id, l.Nome, l.Pais, escudos.Publicavel(l.LogoUrl), l.Esporte, l.Quantidade);

    private static OfertaTurbinadaResposta RespostaOferta(OfertaTurbinada o, PriceBook book) => new(
        o.Id, o.Titulo, o.Criterio, o.OddOriginal, o.OddTurbinada, o.Fator, o.ValorMaximo,
        o.Pernas.Select(p =>
        {
            var v = book.ObterVinculo(p.Selecao);
            return new PernaTurbinadaResposta(p.Jogo.Value, p.Mercado.Value, p.Selecao.Value, v?.RotuloSelecao ?? p.Selecao.Value,
                v?.NomeMercado ?? p.Mercado.Value, v is { Mandante: { } m, Visitante: { } vi } ? $"{m} x {vi}" : p.Jogo.Value,
                p.OddOriginal, p.OddTurbinada, p.Versao);
        }).ToList(),
        o.Pernas.FirstOrDefault()?.Jogo.Value);
}

/// <summary>Dev: Selecao + Odd muda o preco; Mercado (ou a selecao dele) + MercadoAberto suspende/reabre.</summary>
public sealed record SimularMudancaRequest(string? Selecao, string? Mercado, decimal? Odd, bool? MercadoAberto);

/// <summary>
/// Corpo do POST /api/ingestao/encerrar (dev). Status: Encerrado (padrao), Cancelado, Abandonado ou
/// Desistencia (so tenis). Tenis: placar = games de cada jogador e SetsCasa/SetsFora = sets (quem venceu a
/// partida). Desistencia: sets = os COMPLETOS ate ela e VencedorDesistencia = quem avanca ("casa"/"fora").
/// </summary>
public sealed record EncerrarJogoRequest(
    string Jogo, int PlacarCasa, int PlacarFora, string? Status = null, List<string>? MercadosAnulados = null,
    int? SetsCasa = null, int? SetsFora = null, string? VencedorDesistencia = null);
