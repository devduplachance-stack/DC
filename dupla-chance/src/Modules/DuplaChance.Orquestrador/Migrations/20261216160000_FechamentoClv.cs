using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Orquestrador.Migrations
{
    /// <inheritdoc />
    /// <summary>CLV duravel: tabela fechamento_clv (fechamento por selecao, gravado uma vez no inicio do jogo). Aditivo.</summary>
    public partial class FechamentoClv : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "fechamento_clv",
                columns: table => new
                {
                    SelectionId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    MarketId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    FixtureId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ProbJusta = table.Column<decimal>(type: "numeric(9,6)", nullable: false),
                    InicioJogo = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CapturadoEm = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_fechamento_clv", x => x.SelectionId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_fechamento_clv_FixtureId",
                table: "fechamento_clv",
                column: "FixtureId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "fechamento_clv");
        }
    }
}
