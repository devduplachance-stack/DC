using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Orquestrador.Migrations
{
    /// <inheritdoc />
    public partial class LiquidacaoAutomatica : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "FatorDevolucao",
                table: "bilhete_selecao",
                type: "numeric(9,6)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PlacarCasa",
                table: "bilhete_selecao",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PlacarFora",
                table: "bilhete_selecao",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Resultado",
                table: "bilhete_selecao",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ValorPago",
                table: "bilhete",
                type: "numeric(18,2)",
                nullable: true);

            // ValorPago = total devolvido ao cliente, em todo desfecho. Bilhetes liquidados antes desta migracao:
            // Ganho pagou o premio potencial; Devolvido (se houver) devolveu o stake; Perdido, nada.
            migrationBuilder.Sql(
                "UPDATE bilhete SET \"ValorPago\" = CASE \"Status\" WHEN 2 THEN \"PremioPotencial\" WHEN 4 THEN \"Valor\" ELSE 0 END " +
                "WHERE \"Status\" <> 1 AND \"ValorPago\" IS NULL;");

            migrationBuilder.CreateIndex(
                name: "IX_bilhete_selecao_FixtureId",
                table: "bilhete_selecao",
                column: "FixtureId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_bilhete_selecao_FixtureId",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "FatorDevolucao",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "PlacarCasa",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "PlacarFora",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "Resultado",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "ValorPago",
                table: "bilhete");
        }
    }
}
