using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Contratos.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class UploadedPdf : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "template_version_id",
                table: "contracts",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<bool>(
                name: "initials_on_every_page",
                table: "contracts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "signature_places",
                table: "contracts",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            migrationBuilder.AddColumn<string>(
                name: "uploaded_pdf",
                table: "contracts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_contracts_source",
                table: "contracts",
                sql: "(template_version_id IS NULL) <> (uploaded_pdf IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Com algum contrato de PDF no banco, a volta falha na chave estrangeira (e nada muda): é de propósito, para não
            // perder o documento deles. Apague esses contratos antes, se for mesmo voltar.
            migrationBuilder.DropCheckConstraint(
                name: "ck_contracts_source",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "initials_on_every_page",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "signature_places",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "uploaded_pdf",
                table: "contracts");

            migrationBuilder.AlterColumn<Guid>(
                name: "template_version_id",
                table: "contracts",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
