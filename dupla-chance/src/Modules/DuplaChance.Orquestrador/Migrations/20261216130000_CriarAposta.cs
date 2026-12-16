using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Orquestrador.Migrations
{
    /// <inheritdoc />
    /// <summary>Criar Aposta (same-game): modelo de gols, margem e odd base do combo no bilhete (aditivo, nulavel).</summary>
    public partial class CriarAposta : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "MargemCombinada",
                table: "bilhete",
                type: "numeric(9,6)",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "ModeloLambdaCasa",
                table: "bilhete",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "ModeloLambdaFora",
                table: "bilhete",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "ModeloRho",
                table: "bilhete",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "OddBaseCombinada",
                table: "bilhete",
                type: "numeric(18,6)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "MargemCombinada", table: "bilhete");
            migrationBuilder.DropColumn(name: "ModeloLambdaCasa", table: "bilhete");
            migrationBuilder.DropColumn(name: "ModeloLambdaFora", table: "bilhete");
            migrationBuilder.DropColumn(name: "ModeloRho", table: "bilhete");
            migrationBuilder.DropColumn(name: "OddBaseCombinada", table: "bilhete");
        }
    }
}
