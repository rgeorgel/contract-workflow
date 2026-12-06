using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Contratos.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GuidedQuestionnaire : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Questionário guiado. As versões que já existem continuam no formulário, sem perguntas.
            migrationBuilder.AddColumn<string>(
                name: "fill_mode",
                table: "template_versions",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "Form");

            migrationBuilder.AddColumn<string>(
                name: "questions",
                table: "template_versions",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "fill_mode",
                table: "template_versions");

            migrationBuilder.DropColumn(
                name: "questions",
                table: "template_versions");
        }
    }
}
