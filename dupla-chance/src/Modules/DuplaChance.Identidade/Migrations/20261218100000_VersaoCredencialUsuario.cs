using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Identidade.Migrations
{
    /// <summary>
    /// Carimbo de seguranca por usuario. Aditiva: so acrescenta usuario."VersaoCredencial" (integer, default 0, entao
    /// as linhas existentes ficam em 0 e os tokens ja emitidos, sem a claim "cv", continuam valendo ate o 1o reset).
    /// </summary>
    public partial class VersaoCredencialUsuario : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "VersaoCredencial",
                table: "usuario",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "VersaoCredencial",
                table: "usuario");
        }
    }
}
