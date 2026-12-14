using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Lifecycle.Migrations
{
    /// <inheritdoc />
    internal partial class FeatureApprovals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "feature_approvals",
                schema: "plugin_kun_lifecycle",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    feature_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    meaning = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    source_version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    source_revision = table.Column<int>(type: "integer", nullable: true),
                    target_revision = table.Column<int>(type: "integer", nullable: false),
                    required = table.Column<bool>(type: "boolean", nullable: false),
                    @default = table.Column<bool>(name: "default", type: "boolean", nullable: false),
                    platform = table.Column<bool>(type: "boolean", nullable: false),
                    tenant = table.Column<bool>(type: "boolean", nullable: false),
                    approved = table.Column<bool>(type: "boolean", nullable: true),
                    basis = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    decided_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    decided_via = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_feature_approvals", x => new { x.tenant_id, x.plugin_id, x.version, x.feature_id });
                });

            migrationBuilder.CreateIndex(
                name: "ix_feature_approvals_tenant_id",
                schema: "plugin_kun_lifecycle",
                table: "feature_approvals",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_feature_approvals_tenant_id_plugin_id_feature_id_sequence",
                schema: "plugin_kun_lifecycle",
                table: "feature_approvals",
                columns: new[] { "tenant_id", "plugin_id", "feature_id", "sequence" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "feature_approvals",
                schema: "plugin_kun_lifecycle");
        }
    }
}
