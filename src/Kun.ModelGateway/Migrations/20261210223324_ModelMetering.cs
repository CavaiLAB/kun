using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.ModelGateway.Migrations
{
    /// <inheritdoc />
    internal sealed partial class ModelMetering : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "meter_events",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    model_name = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    model_group = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    unit = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    source = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    input_tokens = table.Column<long>(type: "bigint", nullable: false),
                    output_tokens = table.Column<long>(type: "bigint", nullable: false),
                    cached_tokens = table.Column<long>(type: "bigint", nullable: false),
                    credits = table.Column<decimal>(type: "numeric(28,12)", precision: 28, scale: 12, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_meter_events", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "model_limits",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    model_group = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: true),
                    period = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    credits = table.Column<decimal>(type: "numeric(28,12)", precision: 28, scale: 12, nullable: true),
                    default_member_credits = table.Column<decimal>(type: "numeric(28,12)", precision: 28, scale: 12, nullable: true),
                    tokens_per_minute = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_model_limits", x => new { x.tenant_id, x.actor, x.model_group });
                });

            migrationBuilder.CreateTable(
                name: "model_usage_reservations",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    model_name = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    model_group = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    tokens = table.Column<long>(type: "bigint", nullable: false),
                    credits = table.Column<decimal>(type: "numeric(28,12)", precision: 28, scale: 12, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_model_usage_reservations", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_meter_events_tenant_id_actor_model_group_at",
                schema: "plugin_qian_model_gateway",
                table: "meter_events",
                columns: new[] { "tenant_id", "actor", "model_group", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_meter_events_tenant_id_at",
                schema: "plugin_qian_model_gateway",
                table: "meter_events",
                columns: new[] { "tenant_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_model_usage_reservations_tenant_id_expires_at",
                schema: "plugin_qian_model_gateway",
                table: "model_usage_reservations",
                columns: new[] { "tenant_id", "expires_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "meter_events",
                schema: "plugin_qian_model_gateway");

            migrationBuilder.DropTable(
                name: "model_limits",
                schema: "plugin_qian_model_gateway");

            migrationBuilder.DropTable(
                name: "model_usage_reservations",
                schema: "plugin_qian_model_gateway");
        }
    }
}
