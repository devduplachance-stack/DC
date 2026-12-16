using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Orquestrador.Migrations
{
    /// <inheritdoc />
    /// <summary>Liquidacao externa (grade): controle de reenvio e entrega ao gerente persistidos (aditivo, nulavel).</summary>
    public partial class LiquidacaoExternaPersistida : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EncaminhadaAoGerenteEm",
                table: "bilhete_selecao",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "GradeEnviadoEm",
                table: "bilhete_selecao",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "EncaminhadaAoGerenteEm", table: "bilhete_selecao");
            migrationBuilder.DropColumn(name: "GradeEnviadoEm", table: "bilhete_selecao");
        }
    }
}
