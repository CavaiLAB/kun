using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Registry.Migrations
{
    /// <inheritdoc />
    internal partial class InitialRegistry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "plugin_qian_registry");

            migrationBuilder.CreateTable(
                name: "outbox_messages",
                schema: "plugin_qian_registry",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_type_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    payload = table.Column<string>(type: "text", nullable: false),
                    trace_parent = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    trace_state = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    tenant_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    status = table.Column<int>(type: "integer", nullable: false),
                    published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    attempt_count = table.Column<int>(type: "integer", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_outbox_messages", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "plugin_artifacts",
                schema: "plugin_qian_registry",
                columns: table => new
                {
                    digest = table.Column<string>(type: "character varying(71)", maxLength: 71, nullable: false),
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    manifest = table.Column<string>(type: "jsonb", nullable: false),
                    documents = table.Column<string>(type: "jsonb", nullable: false),
                    files = table.Column<string>(type: "jsonb", nullable: false),
                    metadata = table.Column<string>(type: "jsonb", nullable: false),
                    state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    signature_verification = table.Column<string>(type: "jsonb", nullable: true),
                    profile = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    submitted_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_plugin_artifacts", x => x.digest);
                });

            migrationBuilder.CreateTable(
                name: "scope_patches",
                schema: "plugin_qian_registry",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    scope = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    entry_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    plugin = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    plugin_version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    config = table.Column<string>(type: "jsonb", nullable: true),
                    disabled = table.Column<bool>(type: "boolean", nullable: false),
                    disabled_specified = table.Column<bool>(type: "boolean", nullable: false),
                    extensions = table.Column<string>(type: "jsonb", nullable: true),
                    note = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_scope_patches", x => new { x.tenant_id, x.scope, x.entry_id });
                });

            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_status_occurred_at",
                schema: "plugin_qian_registry",
                table: "outbox_messages",
                columns: new[] { "status", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_plugin_artifacts_plugin_id_version",
                schema: "plugin_qian_registry",
                table: "plugin_artifacts",
                columns: new[] { "plugin_id", "version" });

            migrationBuilder.CreateIndex(
                name: "ix_scope_patches_tenant_id",
                schema: "plugin_qian_registry",
                table: "scope_patches",
                column: "tenant_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "outbox_messages",
                schema: "plugin_qian_registry");

            migrationBuilder.DropTable(
                name: "plugin_artifacts",
                schema: "plugin_qian_registry");

            migrationBuilder.DropTable(
                name: "scope_patches",
                schema: "plugin_qian_registry");
        }
    }
}
