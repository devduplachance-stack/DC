using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Orquestrador.Migrations
{
    /// <inheritdoc />
    /// <summary>CLV / hold teorico: prob. justa no aceite e no fechamento por selecao (aditivo, nulavel).</summary>
    public partial class ClvSelecoes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ProbJustaAceite",
                table: "bilhete_selecao",
                type: "numeric(9,6)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ProbJustaFechamento",
                table: "bilhete_selecao",
                type: "numeric(9,6)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "ProbJustaAceite", table: "bilhete_selecao");
            migrationBuilder.DropColumn(name: "ProbJustaFechamento", table: "bilhete_selecao");
        }
    }
}
