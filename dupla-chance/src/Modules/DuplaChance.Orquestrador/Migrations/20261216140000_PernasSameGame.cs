using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Orquestrador.Migrations
{
    /// <inheritdoc />
    /// <summary>Bilhete de pernas: bloco same-game (Criar aposta) dentro da simples/multipla; parametros por selecao do bloco (aditivo, nulavel).</summary>
    public partial class PernasSameGame : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "MargemPerna",
                table: "bilhete_selecao",
                type: "numeric(9,6)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "OddBasePerna",
                table: "bilhete_selecao",
                type: "numeric(18,6)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "OddPerna",
                table: "bilhete_selecao",
                type: "numeric(18,6)",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "PernaLambdaCasa",
                table: "bilhete_selecao",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "PernaLambdaFora",
                table: "bilhete_selecao",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "PernaRho",
                table: "bilhete_selecao",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PernaSameGame",
                table: "bilhete_selecao",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "MargemPerna", table: "bilhete_selecao");
            migrationBuilder.DropColumn(name: "OddBasePerna", table: "bilhete_selecao");
            migrationBuilder.DropColumn(name: "OddPerna", table: "bilhete_selecao");
            migrationBuilder.DropColumn(name: "PernaLambdaCasa", table: "bilhete_selecao");
            migrationBuilder.DropColumn(name: "PernaLambdaFora", table: "bilhete_selecao");
            migrationBuilder.DropColumn(name: "PernaRho", table: "bilhete_selecao");
            migrationBuilder.DropColumn(name: "PernaSameGame", table: "bilhete_selecao");
        }
    }
}
