using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Contratos.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ApprovalWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "approval_flow",
                table: "contracts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "approval_stage_id",
                table: "contracts",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "approval_stage_kind",
                table: "contracts",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "approval_stage_name",
                table: "contracts",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "approval_workflows",
                columns: table => new
                {
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    flow = table.Column<string>(type: "jsonb", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_approval_workflows", x => x.organization_id);
                    table.ForeignKey(
                        name: "fk_approval_workflows_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_contracts_organization_id_approval_stage_kind",
                table: "contracts",
                columns: new[] { "organization_id", "approval_stage_kind" },
                filter: "approval_stage_kind IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "approval_workflows");

            migrationBuilder.DropIndex(
                name: "ix_contracts_organization_id_approval_stage_kind",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "approval_flow",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "approval_stage_id",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "approval_stage_kind",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "approval_stage_name",
                table: "contracts");
        }
    }
}
