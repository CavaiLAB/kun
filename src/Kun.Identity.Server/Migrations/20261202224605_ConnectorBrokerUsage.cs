using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class ConnectorBrokerUsage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "refresh_retry_after",
                schema: "plugin_qian_identity",
                table: "connection_grants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "refresh_started_at",
                schema: "plugin_qian_identity",
                table: "connection_grants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "connection_stream_slots",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    membership_id = table.Column<Guid>(type: "uuid", nullable: false),
                    slot = table.Column<int>(type: "integer", nullable: false),
                    lease_id = table.Column<Guid>(type: "uuid", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_connection_stream_slots", x => new { x.tenant_id, x.membership_id, x.slot });
                });

            migrationBuilder.CreateTable(
                name: "connection_usage",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    membership_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connector_id = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    date = table.Column<DateOnly>(type: "date", nullable: false),
                    requests = table.Column<long>(type: "bigint", nullable: false),
                    refused = table.Column<long>(type: "bigint", nullable: false),
                    upstream_errors = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_connection_usage", x => new { x.tenant_id, x.membership_id, x.connector_id, x.date });
                    table.CheckConstraint("ck_connection_usage_counts", "requests >= refused + upstream_errors AND refused >= 0 AND upstream_errors >= 0");
                });

            migrationBuilder.CreateTable(
                name: "connection_usage_days",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    date = table.Column<DateOnly>(type: "date", nullable: false),
                    owner_tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_connection_usage_days", x => new { x.date, x.owner_tenant_id });
                });

            migrationBuilder.CreateIndex(
                name: "ix_connection_stream_slots_tenant_id",
                schema: "plugin_qian_identity",
                table: "connection_stream_slots",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_connection_usage_tenant_id",
                schema: "plugin_qian_identity",
                table: "connection_usage",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_connection_usage_tenant_id_date_connector_id",
                schema: "plugin_qian_identity",
                table: "connection_usage",
                columns: new[] { "tenant_id", "date", "connector_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "connection_stream_slots",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "connection_usage",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "connection_usage_days",
                schema: "plugin_qian_identity");

            migrationBuilder.DropColumn(
                name: "refresh_retry_after",
                schema: "plugin_qian_identity",
                table: "connection_grants");

            migrationBuilder.DropColumn(
                name: "refresh_started_at",
                schema: "plugin_qian_identity",
                table: "connection_grants");
        }
    }
}
