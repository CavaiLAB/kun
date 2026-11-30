using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Authorization.Rbac.Migrations
{
    /// <inheritdoc />
    internal partial class InitialAuthz : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "plugin_qian_authz");

            migrationBuilder.CreateTable(
                name: "outbox_messages",
                schema: "plugin_qian_authz",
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
                name: "permission_catalogs",
                schema: "plugin_qian_authz",
                columns: table => new
                {
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    snapshot = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_permission_catalogs", x => new { x.plugin_id, x.version });
                });

            migrationBuilder.CreateTable(
                name: "roles",
                schema: "plugin_qian_authz",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    code = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    builtin = table.Column<bool>(type: "boolean", nullable: false),
                    source_pack = table.Column<string>(type: "character varying(384)", maxLength: 384, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_roles", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "subject_identity_revisions",
                schema: "plugin_qian_authz",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    subject_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    subject_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    identity_revision = table.Column<long>(type: "bigint", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_subject_identity_revisions", x => new { x.tenant_id, x.subject_type, x.subject_id });
                });

            migrationBuilder.CreateTable(
                name: "tenant_authz_revisions",
                schema: "plugin_qian_authz",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant_authz_revisions", x => x.tenant_id);
                });

            migrationBuilder.CreateTable(
                name: "tenant_policy_installs",
                schema: "plugin_qian_authz",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant_policy_installs", x => new { x.tenant_id, x.plugin_id });
                });

            migrationBuilder.CreateTable(
                name: "permission_definitions",
                schema: "plugin_qian_authz",
                columns: table => new
                {
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    code = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    resource = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    action = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    risk = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    step_up = table.Column<bool>(type: "boolean", nullable: false),
                    terminals = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_permission_definitions", x => new { x.plugin_id, x.version, x.code });
                    table.ForeignKey(
                        name: "FK_permission_definitions_permission_catalogs_plugin_id_version",
                        columns: x => new { x.plugin_id, x.version },
                        principalSchema: "plugin_qian_authz",
                        principalTable: "permission_catalogs",
                        principalColumns: new[] { "plugin_id", "version" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "policy_packs",
                schema: "plugin_qian_authz",
                columns: table => new
                {
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    role = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    patterns = table.Column<string>(type: "jsonb", nullable: false),
                    grants = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_policy_packs", x => new { x.plugin_id, x.version, x.role });
                    table.ForeignKey(
                        name: "FK_policy_packs_permission_catalogs_plugin_id_version",
                        columns: x => new { x.plugin_id, x.version },
                        principalSchema: "plugin_qian_authz",
                        principalTable: "permission_catalogs",
                        principalColumns: new[] { "plugin_id", "version" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "resource_types",
                schema: "plugin_qian_authz",
                columns: table => new
                {
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    code = table.Column<string>(type: "character varying(384)", maxLength: 384, nullable: false),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_resource_types", x => new { x.plugin_id, x.version, x.code });
                    table.ForeignKey(
                        name: "FK_resource_types_permission_catalogs_plugin_id_version",
                        columns: x => new { x.plugin_id, x.version },
                        principalSchema: "plugin_qian_authz",
                        principalTable: "permission_catalogs",
                        principalColumns: new[] { "plugin_id", "version" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "grants",
                schema: "plugin_qian_authz",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    role_id = table.Column<Guid>(type: "uuid", nullable: false),
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    plugin_version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    permission_code = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    granted_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    resource_ref = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_grants", x => x.id);
                    table.ForeignKey(
                        name: "FK_grants_roles_role_id",
                        column: x => x.role_id,
                        principalSchema: "plugin_qian_authz",
                        principalTable: "roles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "role_assignments",
                schema: "plugin_qian_authz",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    role_id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    subject_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    valid_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    valid_to = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    assigned_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_role_assignments", x => x.id);
                    table.ForeignKey(
                        name: "FK_role_assignments_roles_role_id",
                        column: x => x.role_id,
                        principalSchema: "plugin_qian_authz",
                        principalTable: "roles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_grants_role_id",
                schema: "plugin_qian_authz",
                table: "grants",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "ix_grants_tenant_id_role_id_plugin_id_permission_code_source",
                schema: "plugin_qian_authz",
                table: "grants",
                columns: new[] { "tenant_id", "role_id", "plugin_id", "permission_code", "source" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_status_occurred_at",
                schema: "plugin_qian_authz",
                table: "outbox_messages",
                columns: new[] { "status", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_role_assignments_role_id",
                schema: "plugin_qian_authz",
                table: "role_assignments",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "ix_role_assignments_tenant_id_role_id_subject_type_subject_id",
                schema: "plugin_qian_authz",
                table: "role_assignments",
                columns: new[] { "tenant_id", "role_id", "subject_type", "subject_id" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_roles_tenant_id_code",
                schema: "plugin_qian_authz",
                table: "roles",
                columns: new[] { "tenant_id", "code" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_subject_identity_revisions_tenant_id",
                schema: "plugin_qian_authz",
                table: "subject_identity_revisions",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_tenant_authz_revisions_tenant_id",
                schema: "plugin_qian_authz",
                table: "tenant_authz_revisions",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_tenant_policy_installs_tenant_id",
                schema: "plugin_qian_authz",
                table: "tenant_policy_installs",
                column: "tenant_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "grants",
                schema: "plugin_qian_authz");

            migrationBuilder.DropTable(
                name: "outbox_messages",
                schema: "plugin_qian_authz");

            migrationBuilder.DropTable(
                name: "permission_definitions",
                schema: "plugin_qian_authz");

            migrationBuilder.DropTable(
                name: "policy_packs",
                schema: "plugin_qian_authz");

            migrationBuilder.DropTable(
                name: "resource_types",
                schema: "plugin_qian_authz");

            migrationBuilder.DropTable(
                name: "role_assignments",
                schema: "plugin_qian_authz");

            migrationBuilder.DropTable(
                name: "subject_identity_revisions",
                schema: "plugin_qian_authz");

            migrationBuilder.DropTable(
                name: "tenant_authz_revisions",
                schema: "plugin_qian_authz");

            migrationBuilder.DropTable(
                name: "tenant_policy_installs",
                schema: "plugin_qian_authz");

            migrationBuilder.DropTable(
                name: "permission_catalogs",
                schema: "plugin_qian_authz");

            migrationBuilder.DropTable(
                name: "roles",
                schema: "plugin_qian_authz");
        }
    }
}
