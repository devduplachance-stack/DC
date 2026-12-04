using DuplaChance.Seguranca;
using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DuplaChance.Ingestao;

public sealed class IngestaoModule : IModule
{
    public string Nome => "Ingestao";

    public void RegistrarServicos(IServiceCollection services, IConfiguration config)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<PriceBook>();
        services.AddSingleton<IOddsIngestionPort, PriceBookOddsPort>();

        // Fonte ativa: o feed simulado. ApiFootballFeedSource fica como stub ate existir a chave.
        services.AddSingleton<IOddsFeedSource, FeedSimulado>();

        services.AddSingleton<AtualizadorPrecos>();
        services.AddHostedService<SeedInicialPrecos>();
        // TODO: worker de polling + Redis quando a fonte real entrar.
    }

    public void MapearEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/ingestao/status", (PriceBook book, AtualizadorPrecos atualizador) =>
        {
            var (jogos, mercados, precos) = book.Contagem();
            return Results.Ok(new
            {
                modulo = "Ingestao",
                fonte = atualizador.Fonte,
                jogos,
                mercados,
                precos,
                ultimaAtualizacao = book.UltimaAtualizacao,
            });
        }).WithTags("Ingestao");

        // Publico (vitrine do site): visitante ve jogos e odds sem login. So leitura do book; apostar,
        // saldo e conta continuam exigindo token.
        endpoints.MapGet("/api/ingestao/precos", Ok<List<PrecosJogoResposta>> (PriceBook book) =>
            TypedResults.Ok(book.Listar().Select(j => new PrecosJogoResposta(
                j.Jogo.Id.Value,
                j.Jogo.Mandante,
                j.Jogo.Visitante,
                j.Jogo.Inicio,
                j.Jogo.Status.ToString(),
                j.Mercados.Select(m => new PrecosMercadoResposta(
                    m.Mercado.Id.Value,
                    m.Mercado.Nome,
                    m.Aberto,
                    m.Selecoes.Select(s => new PrecosSelecaoResposta(
                        s.Selecao.Id.Value,
                        s.Selecao.Rotulo,
                        s.Preco?.Odd,
                        s.Preco?.Estado.ToString(),
                        s.Preco?.Version)).ToList())).ToList(),
                j.Jogo.Liga,
                j.Jogo.Pais,
                j.Jogo.Rodada,
                j.Jogo.LigaLogoUrl,
                j.Jogo.MandanteLogoUrl,
                j.Jogo.VisitanteLogoUrl,
                j.Jogo.Estadio,
                j.Jogo.Cidade,
                j.Jogo.Arbitro,
                j.Jogo.ArbitroPais)).ToList()))
            .AllowAnonymous()
            .WithTags("Ingestao");

        // So em Development (gestao): refazer a carga de precos a mao. Em producao a atualizacao vira um
        // JOB (worker de polling da fonte real), nao um endpoint.
        var ambiente = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
        if (ambiente.IsDevelopment())
        {
            endpoints.MapPost("/api/ingestao/atualizar", async (AtualizadorPrecos atualizador, CancellationToken ct)
                => Results.Ok(await atualizador.AtualizarPrecosAsync(ct)))
                .RequireAuthorization(new AuthorizeAttribute { Roles = Perfis.Gestao })
                .WithTags("Ingestao");
        }
    }
}
