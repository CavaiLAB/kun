using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class WeaverDirectoryAndSsoConnector : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "org_external_mappings",
                schema: "plugin_kun_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    connector_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    entity_type = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    external_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    local_id = table.Column<Guid>(type: "uuid", nullable: false),
                    external_code = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    last_synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_org_external_mappings", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "weaver_connector_configs",
                schema: "plugin_kun_identity",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    display_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    base_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    allow_http = table.Column<bool>(type: "boolean", nullable: false),
                    allowed_internal_ips_json = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "[]"),
                    directory_sync_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    sync_app_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    protected_sync_bundle = table.Column<string>(type: "text", nullable: true),
                    has_sync_registration = table.Column<bool>(type: "boolean", nullable: false),
                    subcompany_path = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    department_path = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    job_title_path = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    user_path = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    account_match_rule = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    auto_sync_interval_minutes = table.Column<int>(type: "integer", nullable: false),
                    last_synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_sync_status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    last_sync_summary_json = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "{}"),
                    sso_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    sso_mode = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    sso_client_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    protected_sso_secret = table.Column<string>(type: "text", nullable: true),
                    has_sso_secret = table.Column<bool>(type: "boolean", nullable: false),
                    authorize_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    token_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    profile_path = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    subject_field = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_weaver_connector_configs", x => x.tenant_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_org_external_mappings_tenant_id_connector_id_entity_type_ex~",
                schema: "plugin_kun_identity",
                table: "org_external_mappings",
                columns: new[] { "tenant_id", "connector_id", "entity_type", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_org_external_mappings_tenant_id_connector_id_entity_type_lo~",
                schema: "plugin_kun_identity",
                table: "org_external_mappings",
                columns: new[] { "tenant_id", "connector_id", "entity_type", "local_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "org_external_mappings",
                schema: "plugin_kun_identity");

            migrationBuilder.DropTable(
                name: "weaver_connector_configs",
                schema: "plugin_kun_identity");
        }
    }
}
