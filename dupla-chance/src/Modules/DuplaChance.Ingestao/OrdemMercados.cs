namespace DuplaChance.Ingestao;

/// <summary>
/// Ordem canonica dos mercados de um jogo no book (e no board), pelo tipo; a ordem de chegada so desempata:
/// 1o os mercados-base (1x2/vencedor, dupla chance, empate anula, ambas marcam, totais, handicap);
/// 2o os mercados do modelo de gols (e outros nao classificados);
/// 3o tempo (1o/2o tempo, intervalo/final), escanteios e cartoes.
/// Assim o 1x2 lidera mesmo quando entra no book depois dos exoticos.
/// </summary>
public static class OrdemMercados
{
    private static readonly (string Prefixo, bool Exato, int Rank)[] Regras =
    [
        ("1x2", true, 0), ("vencedor", false, 0),
        ("dupla_chance", true, 1), ("empate_anula", true, 2), ("ambas_marcam", true, 3),
        ("total_gols_", false, 4), ("total_pontos_", false, 4), ("total_games_", false, 4),
        ("handicap_", false, 5), ("hcp_europeu_", false, 6),
        // 2o grupo: modelo de gols
        ("placar_exato", true, 20), ("margem_vitoria", true, 21), ("total_casa_", false, 22), ("total_fora_", false, 22),
        ("times_marcam", true, 23), ("sem_sofrer_", false, 24), ("gols_exatos", true, 25), ("faixa_gols", true, 26),
        ("par_impar", true, 27), ("primeiro_marcar", true, 28), ("ultimo_marcar", true, 28),
        ("resultado_total_", false, 29),
        // 3o grupo: tempo, escanteios, cartoes
        ("primeiro_tempo_", false, 60), ("segundo_tempo_", false, 61), ("tempos_", false, 62), ("intervalo_final", true, 63),
        ("escanteios_", false, 70), ("cartoes_", false, 71),
    ];

    /// <summary>Nao classificado (props, mercados novos...): entre o modelo e os exoticos.</summary>
    public const int RankOutros = 40;

    public static int Prioridade(string tipo)
    {
        foreach (var (prefixo, exato, rank) in Regras)
            if (exato ? string.Equals(tipo, prefixo, StringComparison.Ordinal) : tipo.StartsWith(prefixo, StringComparison.Ordinal))
                return rank;
        return RankOutros;
    }
}
