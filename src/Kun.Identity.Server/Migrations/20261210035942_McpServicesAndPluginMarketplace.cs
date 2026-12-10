using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class McpServicesAndPluginMarketplace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "marketplace_packages",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    source_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    owner_tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: true),
                    primary_kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    origin_badge = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    is_builtin = table.Column<bool>(type: "boolean", nullable: false),
                    display_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    summary = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: false),
                    brand_color = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    verified = table.Column<bool>(type: "boolean", nullable: false),
                    connector_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    latest_version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_marketplace_packages", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "marketplace_releases",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    package_id = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    artifact_digest = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    trust_level = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    surfaces_json = table.Column<string>(type: "jsonb", nullable: false),
                    scan_report_json = table.Column<string>(type: "jsonb", nullable: false),
                    files_json = table.Column<string>(type: "jsonb", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_marketplace_releases", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "marketplace_sources",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    display_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    source_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    location = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    public_keys_json = table.Column<string>(type: "jsonb", nullable: false),
                    default_trust_level = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    allow_code = table.Column<bool>(type: "boolean", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    last_synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_marketplace_sources", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "marketplace_submissions",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: true),
                    submitter_person_id = table.Column<Guid>(type: "uuid", nullable: true),
                    submitter_name = table.Column<string>(type: "text", nullable: false),
                    package_id = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    display_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    primary_kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    origin_badge = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    target_scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    summary = table.Column<string>(type: "text", nullable: false),
                    brand_color = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    connector_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    files_json = table.Column<string>(type: "jsonb", nullable: false),
                    surfaces_json = table.Column<string>(type: "jsonb", nullable: false),
                    scan_report_json = table.Column<string>(type: "jsonb", nullable: false),
                    artifact_digest = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    reviewed_by = table.Column<string>(type: "text", nullable: true),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    review_note = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_marketplace_submissions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "mcp_managed_connectors",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    owner_tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: true),
                    display_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    summary = table.Column<string>(type: "text", nullable: false),
                    origin = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    resource_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    auth_mode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    credential_header = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    credential_prefix = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    secret_ref = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    protected_secret = table.Column<string>(type: "text", nullable: true),
                    has_secret = table.Column<bool>(type: "boolean", nullable: false),
                    o_auth_config_json = table.Column<string>(type: "jsonb", nullable: false),
                    allowed_internal_ips_json = table.Column<string>(type: "jsonb", nullable: false),
                    mcp_apps_policy_json = table.Column<string>(type: "jsonb", nullable: false),
                    approved_snapshot_id = table.Column<Guid>(type: "uuid", nullable: true),
                    approved_schema_digest = table.Column<string>(type: "text", nullable: true),
                    latest_probe_status = table.Column<string>(type: "text", nullable: false),
                    latest_probed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_mcp_managed_connectors", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "mcp_tool_snapshots",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    connector_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    schema_digest = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    tools_json = table.Column<string>(type: "jsonb", nullable: false),
                    ui_resources_json = table.Column<string>(type: "jsonb", nullable: false),
                    status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    approved_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_mcp_tool_snapshots", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "member_plugin_installations",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    membership_id = table.Column<Guid>(type: "uuid", nullable: false),
                    package_id = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    installed_version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    pinned_to_sidebar = table.Column<bool>(type: "boolean", nullable: false),
                    installed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_member_plugin_installations", x => new { x.tenant_id, x.membership_id, x.package_id });
                });

            migrationBuilder.CreateTable(
                name: "tenant_plugin_policies",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    package_id = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    delivery_mode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    pinned_version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    scope_mode = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    allowed_org_ids_json = table.Column<string>(type: "jsonb", nullable: false),
                    include_sub_orgs = table.Column<bool>(type: "boolean", nullable: false),
                    allowed_role_ids_json = table.Column<string>(type: "jsonb", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant_plugin_policies", x => new { x.tenant_id, x.package_id });
                });

            migrationBuilder.CreateIndex(
                name: "ix_marketplace_packages_primary_kind_status",
                schema: "plugin_qian_identity",
                table: "marketplace_packages",
                columns: new[] { "primary_kind", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_marketplace_releases_package_id_version",
                schema: "plugin_qian_identity",
                table: "marketplace_releases",
                columns: new[] { "package_id", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_marketplace_submissions_status_created_at",
                schema: "plugin_qian_identity",
                table: "marketplace_submissions",
                columns: new[] { "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_mcp_tool_snapshots_connector_id_created_at",
                schema: "plugin_qian_identity",
                table: "mcp_tool_snapshots",
                columns: new[] { "connector_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "marketplace_packages",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "marketplace_releases",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "marketplace_sources",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "marketplace_submissions",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "mcp_managed_connectors",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "mcp_tool_snapshots",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "member_plugin_installations",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "tenant_plugin_policies",
                schema: "plugin_qian_identity");
        }
    }
}
