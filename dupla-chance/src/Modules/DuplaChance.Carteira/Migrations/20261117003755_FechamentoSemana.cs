using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DuplaChance.Carteira.Migrations
{
    /// <inheritdoc />
    public partial class FechamentoSemana : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "fechamento_semana",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    Corte = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Resultado = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    APagar = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    SomaAbertos = table.Column<decimal>(type: "numeric(18,2)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_fechamento_semana", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_fechamento_semana_ClientId_Corte",
                table: "fechamento_semana",
                columns: new[] { "ClientId", "Corte" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "fechamento_semana");
        }
    }
}
