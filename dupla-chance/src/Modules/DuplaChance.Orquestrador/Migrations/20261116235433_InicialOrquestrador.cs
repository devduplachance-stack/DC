using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DuplaChance.Orquestrador.Migrations
{
    /// <inheritdoc />
    public partial class InicialOrquestrador : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "bilhete",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<string>(type: "text", nullable: false),
                    Tipo = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Valor = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    OddTotal = table.Column<decimal>(type: "numeric(18,6)", nullable: false),
                    PremioPotencial = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    MesaDeRisco = table.Column<bool>(type: "boolean", nullable: false),
                    MotivoRisco = table.Column<string>(type: "text", nullable: true),
                    CriadoEm = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bilhete", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "bilhete_selecao",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BilheteId = table.Column<Guid>(type: "uuid", nullable: false),
                    FixtureId = table.Column<string>(type: "text", nullable: false),
                    MarketId = table.Column<string>(type: "text", nullable: false),
                    SelectionId = table.Column<string>(type: "text", nullable: false),
                    Odd = table.Column<decimal>(type: "numeric(18,6)", nullable: false),
                    VersaoVista = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bilhete_selecao", x => x.Id);
                    table.ForeignKey(
                        name: "FK_bilhete_selecao_bilhete_BilheteId",
                        column: x => x.BilheteId,
                        principalTable: "bilhete",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_bilhete_ClientId_RequestId",
                table: "bilhete",
                columns: new[] { "ClientId", "RequestId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_bilhete_Status",
                table: "bilhete",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_bilhete_selecao_BilheteId",
                table: "bilhete_selecao",
                column: "BilheteId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bilhete_selecao");

            migrationBuilder.DropTable(
                name: "bilhete");
        }
    }
}
