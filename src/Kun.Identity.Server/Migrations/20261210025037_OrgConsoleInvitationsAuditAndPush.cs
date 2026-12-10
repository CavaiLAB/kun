using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class OrgConsoleInvitationsAuditAndPush : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "agent_services_config",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    document = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agent_services_config", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "notification_messages",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: true),
                    recipient_person_id = table.Column<Guid>(type: "uuid", nullable: true),
                    category = table.Column<string>(type: "text", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    body = table.Column<string>(type: "text", nullable: false),
                    link_route = table.Column<string>(type: "text", nullable: true),
                    audit_ref = table.Column<string>(type: "text", nullable: true),
                    is_read = table.Column<bool>(type: "boolean", nullable: false),
                    email_status = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_notification_messages", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "notification_rules_config",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    document = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_notification_rules_config", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "operation_audit_entries",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    actor = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: true),
                    category = table.Column<string>(type: "text", nullable: false),
                    action = table.Column<string>(type: "text", nullable: false),
                    summary = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    previous_hash = table.Column<string>(type: "text", nullable: false),
                    entry_hash = table.Column<string>(type: "text", nullable: false),
                    payload_json = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_operation_audit_entries", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "org_invitations",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    token_hash = table.Column<string>(type: "text", nullable: false),
                    invite_token = table.Column<string>(type: "text", nullable: false),
                    target_email = table.Column<string>(type: "text", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    position_id = table.Column<Guid>(type: "uuid", nullable: true),
                    role_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    email_delivered = table.Column<bool>(type: "boolean", nullable: false),
                    email_error = table.Column<string>(type: "text", nullable: true),
                    custom_message = table.Column<string>(type: "text", nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_org_invitations", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "org_node_meta",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    code = table.Column<string>(type: "text", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_org_node_meta", x => x.organization_id);
                });

            migrationBuilder.CreateTable(
                name: "org_position_meta",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    position_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    code = table.Column<string>(type: "text", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    constraints_json = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_org_position_meta", x => x.position_id);
                });

            migrationBuilder.CreateTable(
                name: "org_rbac_config",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    document = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_org_rbac_config", x => x.tenant_id);
                });

            migrationBuilder.CreateTable(
                name: "org_spaces",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    code = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    directory_backed = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_org_spaces", x => x.tenant_id);
                });

            migrationBuilder.CreateTable(
                name: "org_join_applications",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    invitation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "text", nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    position_id = table.Column<Guid>(type: "uuid", nullable: true),
                    role_id = table.Column<Guid>(type: "uuid", nullable: true),
                    remark = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reviewed_by = table.Column<string>(type: "text", nullable: true),
                    review_note = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_org_join_applications", x => x.id);
                    table.ForeignKey(
                        name: "FK_org_join_applications_org_invitations_invitation_id",
                        column: x => x.invitation_id,
                        principalSchema: "plugin_qian_identity",
                        principalTable: "org_invitations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_org_join_applications_persons_person_id",
                        column: x => x.person_id,
                        principalSchema: "plugin_qian_identity",
                        principalTable: "persons",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_notification_messages_tenant_id_recipient_person_id_created~",
                schema: "plugin_qian_identity",
                table: "notification_messages",
                columns: new[] { "tenant_id", "recipient_person_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_operation_audit_entries_sequence",
                schema: "plugin_qian_identity",
                table: "operation_audit_entries",
                column: "sequence",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_operation_audit_entries_tenant_id_sequence",
                schema: "plugin_qian_identity",
                table: "operation_audit_entries",
                columns: new[] { "tenant_id", "sequence" });

            migrationBuilder.CreateIndex(
                name: "ix_org_invitations_tenant_id_created_at",
                schema: "plugin_qian_identity",
                table: "org_invitations",
                columns: new[] { "tenant_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_org_invitations_token_hash",
                schema: "plugin_qian_identity",
                table: "org_invitations",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_org_join_applications_invitation_id_person_id",
                schema: "plugin_qian_identity",
                table: "org_join_applications",
                columns: new[] { "invitation_id", "person_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_org_join_applications_person_id_status",
                schema: "plugin_qian_identity",
                table: "org_join_applications",
                columns: new[] { "person_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_org_join_applications_tenant_id_status",
                schema: "plugin_qian_identity",
                table: "org_join_applications",
                columns: new[] { "tenant_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_org_node_meta_tenant_id_code",
                schema: "plugin_qian_identity",
                table: "org_node_meta",
                columns: new[] { "tenant_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_org_position_meta_tenant_id_code",
                schema: "plugin_qian_identity",
                table: "org_position_meta",
                columns: new[] { "tenant_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_org_spaces_code",
                schema: "plugin_qian_identity",
                table: "org_spaces",
                column: "code",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "agent_services_config",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "notification_messages",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "notification_rules_config",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "operation_audit_entries",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "org_join_applications",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "org_node_meta",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "org_position_meta",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "org_rbac_config",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "org_spaces",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "org_invitations",
                schema: "plugin_qian_identity");
        }
    }
}
