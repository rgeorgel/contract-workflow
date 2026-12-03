using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Contratos.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ApiTestMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_contracts_organization_id_api_idempotency_key",
                table: "contracts");

            migrationBuilder.DropIndex(
                name: "ix_contracts_organization_id_number",
                table: "contracts");

            migrationBuilder.AddColumn<bool>(
                name: "is_test",
                table: "webhook_endpoints",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "test_contract_counter",
                table: "organizations",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "is_test",
                table: "contracts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "is_test",
                table: "api_keys",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "ix_contracts_organization_id_is_test_api_idempotency_key",
                table: "contracts",
                columns: new[] { "organization_id", "is_test", "api_idempotency_key" },
                unique: true,
                filter: "api_idempotency_key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_contracts_organization_id_is_test_number",
                table: "contracts",
                columns: new[] { "organization_id", "is_test", "number" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_contracts_organization_id_is_test_api_idempotency_key",
                table: "contracts");

            migrationBuilder.DropIndex(
                name: "ix_contracts_organization_id_is_test_number",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "is_test",
                table: "webhook_endpoints");

            migrationBuilder.DropColumn(
                name: "test_contract_counter",
                table: "organizations");

            migrationBuilder.DropColumn(
                name: "is_test",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "is_test",
                table: "api_keys");

            migrationBuilder.CreateIndex(
                name: "ix_contracts_organization_id_api_idempotency_key",
                table: "contracts",
                columns: new[] { "organization_id", "api_idempotency_key" },
                unique: true,
                filter: "api_idempotency_key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_contracts_organization_id_number",
                table: "contracts",
                columns: new[] { "organization_id", "number" },
                unique: true);
        }
    }
}
