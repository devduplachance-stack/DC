using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Carteira.Migrations
{
    /// <summary>Jogo responsavel: autoexclusao e limites (por aposta e de perda) definidos pelo proprio cliente.</summary>
    public partial class JogoResponsavel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "controle_jogo",
                columns: table => new
                {
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    AutoexcluidoAte = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LimitePorAposta = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                    LimitePerda = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                    PeriodoPerdaDias = table.Column<int>(type: "integer", nullable: false),
                    PendentePorAposta = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                    PendentePerda = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                    PendentePeriodoPerdaDias = table.Column<int>(type: "integer", nullable: true),
                    PendenteVigoraEm = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AtualizadoEm = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_controle_jogo", x => x.ClientId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "controle_jogo");
        }
    }
}
