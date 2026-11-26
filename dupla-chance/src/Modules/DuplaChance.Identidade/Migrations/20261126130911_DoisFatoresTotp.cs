using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Identidade.Migrations
{
    /// <inheritdoc />
    public partial class DoisFatoresTotp : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "TotpAtivo",
                table: "usuario",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TotpSegredo",
                table: "usuario",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "TotpUltimoPasso",
                table: "usuario",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TotpAtivo",
                table: "usuario");

            migrationBuilder.DropColumn(
                name: "TotpSegredo",
                table: "usuario");

            migrationBuilder.DropColumn(
                name: "TotpUltimoPasso",
                table: "usuario");
        }
    }
}
