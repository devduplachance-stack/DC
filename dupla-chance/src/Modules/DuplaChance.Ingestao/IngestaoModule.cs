using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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

        endpoints.MapGet("/api/ingestao/precos", (PriceBook book) => Results.Ok(book.Listar().Select(j => new
        {
            jogo = j.Jogo.Id.Value,
            j.Jogo.Mandante,
            j.Jogo.Visitante,
            j.Jogo.Inicio,
            status = j.Jogo.Status.ToString(),
            mercados = j.Mercados.Select(m => new
            {
                mercado = m.Mercado.Id.Value,
                m.Mercado.Nome,
                m.Aberto,
                selecoes = m.Selecoes.Select(s => new
                {
                    selecao = s.Selecao.Id.Value,
                    s.Selecao.Rotulo,
                    odd = s.Preco?.Odd,
                    estado = s.Preco?.Estado.ToString(),
                    versao = s.Preco?.Version,
                }),
            }),
        }))).WithTags("Ingestao");

        // Refazer o seed: so em dev (sem autenticacao ainda).
        var ambiente = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
        if (ambiente.IsDevelopment())
        {
            endpoints.MapPost("/api/ingestao/atualizar", async (AtualizadorPrecos atualizador, CancellationToken ct)
                => Results.Ok(await atualizador.AtualizarPrecosAsync(ct))).WithTags("Ingestao");
        }
    }
}
