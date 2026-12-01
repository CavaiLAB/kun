using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class ConsentRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "consent_requests",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    binding_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    flow_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    client_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    redirect_uri = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    subject = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: true),
                    membership_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_consent_requests", x => x.binding_hash);
                    table.CheckConstraint("ck_consent_requests_status", "status IN ('pending', 'allowed', 'denied')");
                });

            migrationBuilder.CreateIndex(
                name: "ix_consent_requests_expires_at",
                schema: "plugin_qian_identity",
                table: "consent_requests",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_consent_requests_flow_hash",
                schema: "plugin_qian_identity",
                table: "consent_requests",
                column: "flow_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "consent_requests",
                schema: "plugin_qian_identity");
        }
    }
}
