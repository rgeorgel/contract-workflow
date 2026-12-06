using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Contratos.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ContractTagsAndFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "custom_fields",
                table: "contracts",
                type: "jsonb",
                nullable: false,
                // Contratos que já existem: sem etiquetas e sem campos preenchidos.
                defaultValueSql: "'{}'::jsonb");

            migrationBuilder.AddColumn<List<string>>(
                name: "tags",
                table: "contracts",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");

            migrationBuilder.CreateTable(
                name: "contract_fields",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    label = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    options = table.Column<List<string>>(type: "text[]", nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_contract_fields", x => x.id);
                    table.ForeignKey(
                        name: "fk_contract_fields_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_contracts_tags",
                table: "contracts",
                column: "tags")
                .Annotation("Npgsql:IndexMethod", "GIN");

            migrationBuilder.CreateIndex(
                name: "ix_contract_fields_organization_id_key",
                table: "contract_fields",
                columns: new[] { "organization_id", "key" },
                unique: true);

            // A busca passa a achar o contrato também pelas etiquetas (peso B, como os signatários) e pelos valores
            // dos campos personalizados (peso C, como as variáveis). Os contratos que já existem não têm nenhum dos
            // dois, então não precisam ser recalculados.
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION contracts_search_refresh(p_id uuid) RETURNS void LANGUAGE sql AS $$
                    UPDATE contracts c SET search_vector =
                        setweight(to_tsvector('pt_unaccent', translate(coalesce(c.title, ''), '-/_.:#', '      ')), 'A') ||
                        setweight(to_tsvector('simple', c.number::text || ' ' || lpad(c.number::text, 4, '0')), 'A') ||
                        setweight(to_tsvector('simple', coalesce((
                            SELECT string_agg(immutable_unaccent(s.name) || ' ' || coalesce(s.email, ''), ' ')
                            FROM contract_signers s WHERE s.contract_id = c.id), '')), 'B') ||
                        setweight(to_tsvector('pt_unaccent', translate(array_to_string(c.tags, ' '), '-/_.:#', '      ')), 'B') ||
                        setweight(to_tsvector('pt_unaccent', translate(coalesce((SELECT string_agg(v.value, ' ') FROM jsonb_each_text(c.variable_values) v), ''), '-/_.:#', '      ')), 'C') ||
                        setweight(to_tsvector('pt_unaccent', translate(coalesce((SELECT string_agg(v.value, ' ') FROM jsonb_each_text(c.custom_fields) v), ''), '-/_.:#', '      ')), 'C')
                    WHERE c.id = p_id;
                $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A função volta à versão da migration SearchSeparators antes de as colunas saírem.
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION contracts_search_refresh(p_id uuid) RETURNS void LANGUAGE sql AS $$
                    UPDATE contracts c SET search_vector =
                        setweight(to_tsvector('pt_unaccent', translate(coalesce(c.title, ''), '-/_.:#', '      ')), 'A') ||
                        setweight(to_tsvector('simple', c.number::text || ' ' || lpad(c.number::text, 4, '0')), 'A') ||
                        setweight(to_tsvector('simple', coalesce((
                            SELECT string_agg(immutable_unaccent(s.name) || ' ' || coalesce(s.email, ''), ' ')
                            FROM contract_signers s WHERE s.contract_id = c.id), '')), 'B') ||
                        setweight(to_tsvector('pt_unaccent', translate(coalesce((SELECT string_agg(v.value, ' ') FROM jsonb_each_text(c.variable_values) v), ''), '-/_.:#', '      ')), 'C')
                    WHERE c.id = p_id;
                $$;
                """);

            migrationBuilder.DropTable(
                name: "contract_fields");

            migrationBuilder.DropIndex(
                name: "ix_contracts_tags",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "custom_fields",
                table: "contracts");

            migrationBuilder.DropColumn(
                name: "tags",
                table: "contracts");
        }
    }
}
