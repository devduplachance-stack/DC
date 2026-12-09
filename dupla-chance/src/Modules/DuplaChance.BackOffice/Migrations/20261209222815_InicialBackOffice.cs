using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.BackOffice.Migrations
{
    /// <inheritdoc />
    public partial class InicialBackOffice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "config_odds",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    FatorPercentual = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false),
                    AtualizadoEm = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AtualizadoPor = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_config_odds", x => x.Id);
                    table.CheckConstraint("ck_config_odds_faixa", "\"FatorPercentual\" >= -50 AND \"FatorPercentual\" <= 50");
                    table.CheckConstraint("ck_config_odds_linha_unica", "\"Id\" = 1");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "config_odds");
        }
    }
}
