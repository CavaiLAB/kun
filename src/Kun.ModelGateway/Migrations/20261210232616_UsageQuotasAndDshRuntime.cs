using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.ModelGateway.Migrations
{
    /// <inheritdoc />
    internal partial class UsageQuotasAndDshRuntime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dsh_runtime_policies",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    scope_key = table.Column<string>(type: "text", nullable: false),
                    document = table.Column<string>(type: "jsonb", nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dsh_runtime_policies", x => x.scope_key);
                });

            migrationBuilder.CreateTable(
                name: "model_usage_daily",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    day = table.Column<string>(type: "text", nullable: false),
                    requests = table.Column<int>(type: "integer", nullable: false),
                    prompt_tokens = table.Column<long>(type: "bigint", nullable: false),
                    completion_tokens = table.Column<long>(type: "bigint", nullable: false),
                    cached_tokens = table.Column<long>(type: "bigint", nullable: false),
                    total_tokens = table.Column<long>(type: "bigint", nullable: false),
                    credits = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    max_duration_ms = table.Column<long>(type: "bigint", nullable: false),
                    total_duration_ms = table.Column<long>(type: "bigint", nullable: false),
                    fast_requests = table.Column<int>(type: "integer", nullable: false),
                    model_breakdown = table.Column<string>(type: "jsonb", nullable: false),
                    effort_breakdown = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_model_usage_daily", x => new { x.tenant_id, x.subject, x.day });
                });

            migrationBuilder.CreateTable(
                name: "model_usage_events",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    day = table.Column<string>(type: "text", nullable: false),
                    logical_model = table.Column<string>(type: "text", nullable: false),
                    upstream_id = table.Column<string>(type: "text", nullable: false),
                    streaming = table.Column<bool>(type: "boolean", nullable: false),
                    reasoning_effort = table.Column<string>(type: "text", nullable: false),
                    fast_mode = table.Column<bool>(type: "boolean", nullable: false),
                    prompt_tokens = table.Column<long>(type: "bigint", nullable: false),
                    completion_tokens = table.Column<long>(type: "bigint", nullable: false),
                    cached_tokens = table.Column<long>(type: "bigint", nullable: false),
                    total_tokens = table.Column<long>(type: "bigint", nullable: false),
                    credits = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    duration_ms = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_model_usage_events", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "quota_tiers",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: false),
                    period = table.Column<string>(type: "text", nullable: false),
                    token_limit = table.Column<long>(type: "bigint", nullable: true),
                    credit_limit = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    alert_percent = table.Column<int>(type: "integer", nullable: false),
                    max_reasoning_effort = table.Column<string>(type: "text", nullable: true),
                    is_default = table.Column<bool>(type: "boolean", nullable: false),
                    is_builtin = table.Column<bool>(type: "boolean", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_quota_tiers", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "tenant_quota_policies",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    scope_key = table.Column<string>(type: "text", nullable: false),
                    default_tier_id = table.Column<string>(type: "text", nullable: false),
                    enforce_quota = table.Column<bool>(type: "boolean", nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant_quota_policies", x => x.scope_key);
                });

            migrationBuilder.CreateTable(
                name: "user_quotas",
                schema: "plugin_qian_model_gateway",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: true),
                    handle = table.Column<string>(type: "text", nullable: true),
                    tier_id = table.Column<string>(type: "text", nullable: true),
                    bonus_tokens = table.Column<long>(type: "bigint", nullable: false),
                    bonus_credits = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    custom_token_limit = table.Column<long>(type: "bigint", nullable: true),
                    custom_credit_limit = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: true),
                    suspended = table.Column<bool>(type: "boolean", nullable: false),
                    note = table.Column<string>(type: "text", nullable: true),
                    cycle_reset_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_quotas", x => new { x.tenant_id, x.subject });
                });

            migrationBuilder.CreateIndex(
                name: "ix_model_usage_daily_day",
                schema: "plugin_qian_model_gateway",
                table: "model_usage_daily",
                column: "day");

            migrationBuilder.CreateIndex(
                name: "ix_model_usage_daily_subject_day",
                schema: "plugin_qian_model_gateway",
                table: "model_usage_daily",
                columns: new[] { "subject", "day" });

            migrationBuilder.CreateIndex(
                name: "ix_model_usage_events_occurred_at",
                schema: "plugin_qian_model_gateway",
                table: "model_usage_events",
                column: "occurred_at");

            migrationBuilder.CreateIndex(
                name: "ix_model_usage_events_tenant_id_subject_occurred_at",
                schema: "plugin_qian_model_gateway",
                table: "model_usage_events",
                columns: new[] { "tenant_id", "subject", "occurred_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dsh_runtime_policies",
                schema: "plugin_qian_model_gateway");

            migrationBuilder.DropTable(
                name: "model_usage_daily",
                schema: "plugin_qian_model_gateway");

            migrationBuilder.DropTable(
                name: "model_usage_events",
                schema: "plugin_qian_model_gateway");

            migrationBuilder.DropTable(
                name: "quota_tiers",
                schema: "plugin_qian_model_gateway");

            migrationBuilder.DropTable(
                name: "tenant_quota_policies",
                schema: "plugin_qian_model_gateway");

            migrationBuilder.DropTable(
                name: "user_quotas",
                schema: "plugin_qian_model_gateway");
        }
    }
}
