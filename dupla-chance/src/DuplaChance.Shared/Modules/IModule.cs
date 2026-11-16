using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Builder;

namespace DuplaChance.Shared.Modules;

/// <summary>
/// Monolito modular: cada modulo registra seus servicos e seus endpoints por aqui.
/// A fronteira e esta interface. Um modulo nunca referencia o banco de outro.
/// </summary>
public interface IModule
{
    string Nome { get; }
    void RegistrarServicos(IServiceCollection services, IConfiguration config);
    void MapearEndpoints(IEndpointRouteBuilder endpoints);
}
