using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Contratos.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ContractTrashAndNotes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "delete_in_provider_on_purge",
                table: "contracts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "deleted_at",
                table: "contracts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "deleted_by",
                table: "contracts",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "contract_notes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    contract_id = table.Column<Guid>(type: "uuid", nullable: false),
                    author_id = table.Column<Guid>(type: "uuid", nullable: false),
                    text = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    mentioned_user_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_contract_notes", x => x.id);
                    table.ForeignKey(
                        name: "fk_contract_notes_contracts_contract_id",
                        column: x => x.contract_id,
                        principalTable: "contracts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_contract_notes_users_author_id",
                        column: x => x.author_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_contracts_organization_id_deleted_at",
                table: "contracts",
                columns: new[] { "organization_id", "deleted_at" },
                filter: "deleted_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_contracts_trash_purge",
                table: "contracts",
                column: "deleted_at",
                filter: "deleted_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_contract_notes_author_id",
                table: "contract_notes",
                column: "author_id");

            migrationBuilder.CreateIndex(
                name: "ix_contract_notes_contract_id_created_at",
                table: "contract_notes",
                columns: new[] { "contract_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "contract_notes");

            migrationBuilder.DropIndex(
                name: "ix_contracts_organization_id_deleted_at",
                table: "contracts");

            migrationBuilder.DropIndex(
                name: "ix_contracts_trash_purge",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "delete_in_provider_on_purge",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "deleted_at",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "deleted_by",
                table: "contracts");
        }
    }
}
