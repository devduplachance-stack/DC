namespace DuplaChance.Ingestao;

/// <summary>
/// "Feed:Tenis": tenis ATP (ATP Tour e as chaves masculinas dos Grand Slams; nada de WTA).
/// Habilitado (padrao false; true no appsettings.Development):
/// <list type="bullet">
/// <item>The Odds API: a cada atualizacao consulta /sports (sem custo) e acrescenta os torneios
/// "tennis_atp_*" ativos aos sports buscados (1 chamada /odds por torneio ativo);</item>
/// <item>feed simulado com o ao vivo ligado: o simulador poe um jogo de tenis ao vivo (para demonstrar
/// o fluxo inteiro fora da temporada).</item>
/// </list>
/// </summary>
public sealed class FeedTenisOpcoes
{
    public const string Secao = "Feed:Tenis";

    public bool Habilitado { get; set; }
}
