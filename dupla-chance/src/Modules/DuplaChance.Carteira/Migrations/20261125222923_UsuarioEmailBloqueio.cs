using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Carteira.Migrations
{
    /// <inheritdoc />
    public partial class UsuarioEmailBloqueio : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "UsuarioEmail",
                table: "registro_bloqueio",
                type: "character varying(254)",
                maxLength: 254,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UsuarioEmail",
                table: "registro_bloqueio");
        }
    }
}
