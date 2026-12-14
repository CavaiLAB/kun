using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Registry.Migrations
{
    /// <inheritdoc />
    internal partial class FeaturePolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "platform_feature_policies",
                schema: "plugin_kun_registry",
                columns: table => new
                {
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    feature_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    meaning = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: true),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_platform_feature_policies", x => new { x.plugin_id, x.feature_id });
                });

            migrationBuilder.CreateTable(
                name: "tenant_feature_policies",
                schema: "plugin_kun_registry",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    feature_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    meaning = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: true),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant_feature_policies", x => new { x.tenant_id, x.plugin_id, x.feature_id });
                });

            migrationBuilder.CreateIndex(
                name: "ix_tenant_feature_policies_tenant_id",
                schema: "plugin_kun_registry",
                table: "tenant_feature_policies",
                column: "tenant_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "platform_feature_policies",
                schema: "plugin_kun_registry");

            migrationBuilder.DropTable(
                name: "tenant_feature_policies",
                schema: "plugin_kun_registry");
        }
    }
}
