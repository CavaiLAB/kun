using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.ModelGateway.Migrations
{
    /// <inheritdoc />
    internal partial class ProviderDirectoryCacheAndConfigVault : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "vault_item_id",
                schema: "plugin_qian_model_gateway",
                table: "upstreams",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "provider_directory_snapshots",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    source_key = table.Column<string>(type: "text", nullable: false),
                    compressed_payload = table.Column<byte[]>(type: "bytea", nullable: false),
                    provider_count = table.Column<int>(type: "integer", nullable: false),
                    model_count = table.Column<int>(type: "integer", nullable: false),
                    fetched_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_provider_directory_snapshots", x => x.source_key);
                });

            migrationBuilder.CreateTable(
                name: "vault_items",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    category = table.Column<string>(type: "text", nullable: false),
                    environment = table.Column<string>(type: "text", nullable: false),
                    folder_path = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: false),
                    target_url = table.Column<string>(type: "text", nullable: true),
                    provider_preset = table.Column<string>(type: "text", nullable: true),
                    tags = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    entries = table.Column<string>(type: "jsonb", nullable: false),
                    current_version = table.Column<int>(type: "integer", nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: false),
                    last_rotated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vault_items", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "vault_versions",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    item_id = table.Column<string>(type: "text", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    entries = table.Column<string>(type: "jsonb", nullable: false),
                    summary = table.Column<string>(type: "text", nullable: false),
                    changed_keys = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vault_versions", x => new { x.item_id, x.version });
                    table.ForeignKey(
                        name: "FK_vault_versions_vault_items_item_id",
                        column: x => x.item_id,
                        principalSchema: "plugin_qian_model_gateway",
                        principalTable: "vault_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_upstreams_vault_item_id",
                schema: "plugin_qian_model_gateway",
                table: "upstreams",
                column: "vault_item_id");

            migrationBuilder.CreateIndex(
                name: "ix_vault_items_category_environment",
                schema: "plugin_qian_model_gateway",
                table: "vault_items",
                columns: new[] { "category", "environment" });

            migrationBuilder.AddForeignKey(
                name: "FK_upstreams_vault_items_vault_item_id",
                schema: "plugin_qian_model_gateway",
                table: "upstreams",
                column: "vault_item_id",
                principalSchema: "plugin_qian_model_gateway",
                principalTable: "vault_items",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_upstreams_vault_items_vault_item_id",
                schema: "plugin_qian_model_gateway",
                table: "upstreams");

            migrationBuilder.DropTable(
                name: "provider_directory_snapshots",
                schema: "plugin_qian_model_gateway");

            migrationBuilder.DropTable(
                name: "vault_versions",
                schema: "plugin_qian_model_gateway");

            migrationBuilder.DropTable(
                name: "vault_items",
                schema: "plugin_qian_model_gateway");

            migrationBuilder.DropIndex(
                name: "ix_upstreams_vault_item_id",
                schema: "plugin_qian_model_gateway",
                table: "upstreams");

            migrationBuilder.DropColumn(
                name: "vault_item_id",
                schema: "plugin_qian_model_gateway",
                table: "upstreams");
        }
    }
}
