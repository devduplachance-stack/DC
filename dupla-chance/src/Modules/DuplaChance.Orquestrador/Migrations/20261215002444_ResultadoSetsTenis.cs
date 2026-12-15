using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Orquestrador.Migrations
{
    /// <inheritdoc />
    public partial class ResultadoSetsTenis : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SetsCasa",
                table: "resultado_jogo",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SetsFora",
                table: "resultado_jogo",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SetsCasa",
                table: "resultado_jogo");

            migrationBuilder.DropColumn(
                name: "SetsFora",
                table: "resultado_jogo");
        }
    }
}
