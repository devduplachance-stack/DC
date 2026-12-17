using DuplaChance.Shared.Contracts;
using DuplaChance.Shared.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DuplaChance.Carteira;

/// <summary>Secao "JogoResponsavel".</summary>
public sealed class JogoResponsavelOpcoes
{
    public const string Secao = "JogoResponsavel";

    /// <summary>Espera para AFROUXAR um limite (aumentar ou remover). Apertar vale na hora. 0 = sem espera.</summary>
    public int EsperaAfrouxarHoras { get; set; } = 24;
}

/// <summary>Autosservico de jogo responsavel do cliente (Carteira) e a porta que o aceite consulta.</summary>
public sealed class ControleJogoService : IControleJogoPort
{
    private readonly CarteiraDbContext _db;
    private readonly TimeSpan _espera;

    public ControleJogoService(CarteiraDbContext db, IOptions<JogoResponsavelOpcoes>? opcoes = null)
    {
        _db = db;
        _espera = TimeSpan.FromHours(Math.Max(0, (opcoes?.Value ?? new JogoResponsavelOpcoes()).EsperaAfrouxarHoras));
    }

    public ControleJogo? Ler(Guid cliente) => _db.ControlesJogo.AsNoTracking().FirstOrDefault(c => c.ClientId == cliente);

    public ControleJogoCliente? Obter(ClientId cliente, DateTimeOffset agora)
    {
        if (Ler(cliente.Value) is not { } c) return null;
        var (porAposta, perda, periodo) = c.Efetivos(agora);
        return new ControleJogoCliente(c.AutoexcluidoAte, porAposta, perda, periodo);
    }

    public ControleJogo Autoexcluir(Guid cliente, int dias, DateTimeOffset agora)
        => Alterar(cliente, agora, c => c.Autoexcluir(dias, agora));

    public ControleJogo DefinirLimites(Guid cliente, decimal? porAposta, decimal? perda, int periodoPerdaDias, DateTimeOffset agora)
        => Alterar(cliente, agora, c => c.DefinirLimites(porAposta, perda, periodoPerdaDias, agora, _espera));

    private ControleJogo Alterar(Guid cliente, DateTimeOffset agora, Action<ControleJogo> mudar)
    {
        var c = _db.ControlesJogo.FirstOrDefault(x => x.ClientId == cliente);
        if (c is null)
        {
            c = new ControleJogo(cliente);
            _db.ControlesJogo.Add(c);
        }
        c.Efetivar(agora);
        mudar(c);
        _db.SaveChanges();
        return c;
    }
}
