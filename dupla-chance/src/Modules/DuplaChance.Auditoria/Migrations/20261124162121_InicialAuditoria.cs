using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DuplaChance.Auditoria.Migrations
{
    /// <inheritdoc />
    public partial class InicialAuditoria : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "auditoria_evento",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Acao = table.Column<int>(type: "integer", nullable: false),
                    AtorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    AtorPerfil = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ClienteId = table.Column<Guid>(type: "uuid", nullable: true),
                    BilheteId = table.Column<Guid>(type: "uuid", nullable: true),
                    Detalhes = table.Column<string>(type: "text", nullable: false),
                    Em = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_auditoria_evento", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_auditoria_evento_ClienteId",
                table: "auditoria_evento",
                column: "ClienteId");

            migrationBuilder.CreateIndex(
                name: "IX_auditoria_evento_Em",
                table: "auditoria_evento",
                column: "Em");

            // Imutavel no proprio banco: qualquer UPDATE ou DELETE na trilha e rejeitado.
            migrationBuilder.Sql("""
                CREATE FUNCTION auditoria_evento_somente_insercao() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'auditoria_evento e somente insercao (% recusado)', TG_OP;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER auditoria_evento_imutavel
                    BEFORE UPDATE OR DELETE ON auditoria_evento
                    FOR EACH ROW EXECUTE FUNCTION auditoria_evento_somente_insercao();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS auditoria_evento_imutavel ON auditoria_evento;
                DROP FUNCTION IF EXISTS auditoria_evento_somente_insercao();
                """);

            migrationBuilder.DropTable(
                name: "auditoria_evento");
        }
    }
}
