using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Contratos.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DepartmentVisibility : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "department_id",
                table: "templates",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "department_visibility",
                table: "organizations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "department_id",
                table: "contracts",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_templates_department_id",
                table: "templates",
                column: "department_id");

            migrationBuilder.CreateIndex(
                name: "ix_contracts_department_id",
                table: "contracts",
                column: "department_id");

            migrationBuilder.CreateIndex(
                name: "ix_contracts_organization_id_department_id",
                table: "contracts",
                columns: new[] { "organization_id", "department_id" },
                filter: "department_id IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "fk_contracts_departments_department_id",
                table: "contracts",
                column: "department_id",
                principalTable: "departments",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_templates_departments_department_id",
                table: "templates",
                column: "department_id",
                principalTable: "departments",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_contracts_departments_department_id",
                table: "contracts");

            migrationBuilder.DropForeignKey(
                name: "fk_templates_departments_department_id",
                table: "templates");

            migrationBuilder.DropIndex(
                name: "ix_templates_department_id",
                table: "templates");

            migrationBuilder.DropIndex(
                name: "ix_contracts_department_id",
                table: "contracts");

            migrationBuilder.DropIndex(
                name: "ix_contracts_organization_id_department_id",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "department_id",
                table: "templates");

            migrationBuilder.DropColumn(
                name: "department_visibility",
                table: "organizations");

            migrationBuilder.DropColumn(
                name: "department_id",
                table: "contracts");
        }
    }
}
