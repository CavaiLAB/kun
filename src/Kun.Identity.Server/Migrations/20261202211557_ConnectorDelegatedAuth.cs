using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class ConnectorDelegatedAuth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "client_id",
                schema: "plugin_qian_identity",
                table: "connector_flows",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(100)",
                oldMaxLength: 100);

            migrationBuilder.AddColumn<string>(
                name: "expected_issuer",
                schema: "plugin_qian_identity",
                table: "connector_flows",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "issuer_parameter_supported",
                schema: "plugin_qian_identity",
                table: "connector_flows",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "purpose",
                schema: "plugin_qian_identity",
                table: "connector_flows",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "login");

            migrationBuilder.AddColumn<string[]>(
                name: "requested_scopes",
                schema: "plugin_qian_identity",
                table: "connector_flows",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<Guid>(
                name: "session_id",
                schema: "plugin_qian_identity",
                table: "connector_flows",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "connection_grants",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    membership_id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connector_id = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    issuer = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    resource = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    client_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    scopes = table.Column<string[]>(type: "text[]", nullable: false),
                    token_ref = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    token_version = table.Column<long>(type: "bigint", nullable: false),
                    access_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    has_refresh_token = table.Column<bool>(type: "boolean", nullable: false),
                    status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    reauth_reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    revoke_reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    revoked_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    upstream_revocation = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    connected_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_refreshed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_connection_grants", x => x.id);
                    table.CheckConstraint("ck_connection_grants_reauth_reason", "reauth_reason IS NULL OR reauth_reason IN ('refresh_rejected', 'upstream_unauthorized', 'registration_changed', 'token_write_failed')");
                    table.CheckConstraint("ck_connection_grants_status", "status IN ('active', 'reauth_required', 'disconnecting')");
                    table.ForeignKey(
                        name: "FK_connection_grants_memberships_tenant_id_membership_id",
                        columns: x => new { x.tenant_id, x.membership_id },
                        principalSchema: "plugin_qian_identity",
                        principalTable: "memberships",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_connection_grants_persons_person_id",
                        column: x => x.person_id,
                        principalSchema: "plugin_qian_identity",
                        principalTable: "persons",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "connection_revocations",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    grant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    upstream_result = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_connection_revocations", x => x.grant_id);
                });

            migrationBuilder.CreateTable(
                name: "tenant_connector_settings",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    connector_id = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant_connector_settings", x => x.id);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_connector_flows_purpose",
                schema: "plugin_qian_identity",
                table: "connector_flows",
                sql: "purpose IN ('login', 'connection')");

            migrationBuilder.CreateIndex(
                name: "ix_connection_grants_active_member_connector",
                schema: "plugin_qian_identity",
                table: "connection_grants",
                columns: new[] { "tenant_id", "membership_id", "connector_id" },
                unique: true,
                filter: "status <> 'disconnecting'");

            migrationBuilder.CreateIndex(
                name: "ix_connection_grants_person_id",
                schema: "plugin_qian_identity",
                table: "connection_grants",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "ix_connection_grants_tenant_id",
                schema: "plugin_qian_identity",
                table: "connection_grants",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_connection_grants_tenant_id_connected_at_id",
                schema: "plugin_qian_identity",
                table: "connection_grants",
                columns: new[] { "tenant_id", "connected_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_connection_grants_tenant_id_connector_id_status",
                schema: "plugin_qian_identity",
                table: "connection_grants",
                columns: new[] { "tenant_id", "connector_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_connection_revocations_next_attempt_at_created_at",
                schema: "plugin_qian_identity",
                table: "connection_revocations",
                columns: new[] { "next_attempt_at", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_tenant_connector_settings_tenant_id",
                schema: "plugin_qian_identity",
                table: "tenant_connector_settings",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_tenant_connector_settings_tenant_id_connector_id",
                schema: "plugin_qian_identity",
                table: "tenant_connector_settings",
                columns: new[] { "tenant_id", "connector_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "connection_grants",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "connection_revocations",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "tenant_connector_settings",
                schema: "plugin_qian_identity");

            migrationBuilder.DropCheckConstraint(
                name: "ck_connector_flows_purpose",
                schema: "plugin_qian_identity",
                table: "connector_flows");

            migrationBuilder.DropColumn(
                name: "expected_issuer",
                schema: "plugin_qian_identity",
                table: "connector_flows");

            migrationBuilder.DropColumn(
                name: "issuer_parameter_supported",
                schema: "plugin_qian_identity",
                table: "connector_flows");

            migrationBuilder.DropColumn(
                name: "purpose",
                schema: "plugin_qian_identity",
                table: "connector_flows");

            migrationBuilder.DropColumn(
                name: "requested_scopes",
                schema: "plugin_qian_identity",
                table: "connector_flows");

            migrationBuilder.DropColumn(
                name: "session_id",
                schema: "plugin_qian_identity",
                table: "connector_flows");

            migrationBuilder.AlterColumn<string>(
                name: "client_id",
                schema: "plugin_qian_identity",
                table: "connector_flows",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(256)",
                oldMaxLength: 256);
        }
    }
}
