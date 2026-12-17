using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Orquestrador.Migrations
{
    /// <summary>
    /// Placar do intervalo no resultado do jogo (futebol): liquida os mercados de tempo pelo placar de cada periodo.
    /// Aditiva: duas colunas nullable em resultado_jogo (resultados anteriores ficam sem intervalo).
    /// </summary>
    public partial class IntervaloResultadoJogo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "IntervaloCasa",
                table: "resultado_jogo",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "IntervaloFora",
                table: "resultado_jogo",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IntervaloCasa",
                table: "resultado_jogo");

            migrationBuilder.DropColumn(
                name: "IntervaloFora",
                table: "resultado_jogo");
        }
    }
}
