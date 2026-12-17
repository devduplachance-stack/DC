using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DuplaChance.Identidade.Migrations
{
    /// <summary>
    /// Celular e endereco do cliente (cadastro). Aditiva: colunas nullable em perfil_cliente, porque quem se cadastrou
    /// antes nao tem esses dados; o cadastro novo exige todos (menos o complemento) na validacao.
    /// </summary>
    public partial class ContatoEnderecoCliente : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Celular",
                table: "perfil_cliente",
                type: "character(11)",
                fixedLength: true,
                maxLength: 11,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EnderecoCep",
                table: "perfil_cliente",
                type: "character(8)",
                fixedLength: true,
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EnderecoRua",
                table: "perfil_cliente",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EnderecoNumero",
                table: "perfil_cliente",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EnderecoComplemento",
                table: "perfil_cliente",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EnderecoBairro",
                table: "perfil_cliente",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EnderecoCidade",
                table: "perfil_cliente",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EnderecoUf",
                table: "perfil_cliente",
                type: "character(2)",
                fixedLength: true,
                maxLength: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "Celular", table: "perfil_cliente");
            migrationBuilder.DropColumn(name: "EnderecoCep", table: "perfil_cliente");
            migrationBuilder.DropColumn(name: "EnderecoRua", table: "perfil_cliente");
            migrationBuilder.DropColumn(name: "EnderecoNumero", table: "perfil_cliente");
            migrationBuilder.DropColumn(name: "EnderecoComplemento", table: "perfil_cliente");
            migrationBuilder.DropColumn(name: "EnderecoBairro", table: "perfil_cliente");
            migrationBuilder.DropColumn(name: "EnderecoCidade", table: "perfil_cliente");
            migrationBuilder.DropColumn(name: "EnderecoUf", table: "perfil_cliente");
        }
    }
}
