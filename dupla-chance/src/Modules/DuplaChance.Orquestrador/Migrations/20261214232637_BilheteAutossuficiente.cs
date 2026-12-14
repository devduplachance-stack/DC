using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Orquestrador.Migrations
{
    /// <inheritdoc />
    public partial class BilheteAutossuficiente : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Descricao congelada no aceite (nomes, mercado, rotulo, linha). Backfill dos bilhetes antigos: os
            // nomes so existem no price book (em memoria), entao quem preenche e a varredura da liquidacao
            // (DescricoesBilhetes), do book enquanto o jogo estiver la; senao ficam null.
            migrationBuilder.AddColumn<bool>(
                name: "AguardandoManual",
                table: "bilhete_selecao",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Competicao",
                table: "bilhete_selecao",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "Linha",
                table: "bilhete_selecao",
                type: "numeric(9,2)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Mandante",
                table: "bilhete_selecao",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NomeMercado",
                table: "bilhete_selecao",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RotuloSelecao",
                table: "bilhete_selecao",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Visitante",
                table: "bilhete_selecao",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "resultado_jogo",
                columns: table => new
                {
                    JogoId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    PlacarCasa = table.Column<int>(type: "integer", nullable: false),
                    PlacarFora = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    MercadosAnulados = table.Column<string>(type: "text", nullable: true),
                    EncerradoEm = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RegistradoEm = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_resultado_jogo", x => x.JogoId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "resultado_jogo");

            migrationBuilder.DropColumn(
                name: "AguardandoManual",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "Competicao",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "Linha",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "Mandante",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "NomeMercado",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "RotuloSelecao",
                table: "bilhete_selecao");

            migrationBuilder.DropColumn(
                name: "Visitante",
                table: "bilhete_selecao");
        }
    }
}
