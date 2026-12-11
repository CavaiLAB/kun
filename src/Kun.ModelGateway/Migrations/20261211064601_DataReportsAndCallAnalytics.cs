using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.ModelGateway.Migrations
{
    /// <inheritdoc />
    internal partial class DataReportsAndCallAnalytics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "agent_role",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "main");

            migrationBuilder.AddColumn<long>(
                name: "cache_write_tokens",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "decode_ms",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "dsh_version",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "character varying(48)",
                maxLength: 48,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "error_code",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "finish_reason",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "stop");

            migrationBuilder.AddColumn<int>(
                name: "http_status",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "integer",
                nullable: false,
                defaultValue: 200);

            migrationBuilder.AddColumn<string>(
                name: "parent_session_id",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "reasoning_tokens",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "request_id",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "retry_count",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "run_mode",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "default");

            migrationBuilder.AddColumn<string>(
                name: "runtime_host",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "desktop");

            migrationBuilder.AddColumn<string>(
                name: "served_model",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "session_id",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "step_number",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "tools_count",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ttft_ms",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "turn_number",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "credit_ledger_entries",
                schema: "plugin_kun_model_gateway",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    day = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    entry_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    session_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    call_event_id = table.Column<Guid>(type: "uuid", nullable: true),
                    title = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: false),
                    subtitle = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: true),
                    logical_model = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    delta_credits = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    delta_tokens = table.Column<long>(type: "bigint", nullable: false),
                    cached_tokens = table.Column<long>(type: "bigint", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_credit_ledger_entries", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "dsh_member_daily_activities",
                schema: "plugin_kun_model_gateway",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    day = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    active_seconds = table.Column<int>(type: "integer", nullable: false),
                    sessions_count = table.Column<int>(type: "integer", nullable: false),
                    turns_count = table.Column<int>(type: "integer", nullable: false),
                    steps_count = table.Column<int>(type: "integer", nullable: false),
                    tool_calls_count = table.Column<int>(type: "integer", nullable: false),
                    plugin_calls_count = table.Column<int>(type: "integer", nullable: false),
                    mcp_calls_count = table.Column<int>(type: "integer", nullable: false),
                    skill_loads_count = table.Column<int>(type: "integer", nullable: false),
                    subagents_spawned = table.Column<int>(type: "integer", nullable: false),
                    files_read = table.Column<int>(type: "integer", nullable: false),
                    files_written = table.Column<int>(type: "integer", nullable: false),
                    lines_added = table.Column<int>(type: "integer", nullable: false),
                    lines_removed = table.Column<int>(type: "integer", nullable: false),
                    commands_run = table.Column<int>(type: "integer", nullable: false),
                    commands_succeeded = table.Column<int>(type: "integer", nullable: false),
                    scheduled_jobs_run = table.Column<int>(type: "integer", nullable: false),
                    sandbox_sessions = table.Column<int>(type: "integer", nullable: false),
                    runtime_host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "desktop"),
                    dsh_version = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false, defaultValue: ""),
                    enabled_plugins = table.Column<string>(type: "jsonb", nullable: false),
                    workspaces = table.Column<string>(type: "jsonb", nullable: false),
                    program_counts = table.Column<string>(type: "jsonb", nullable: false),
                    first_active_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_active_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dsh_member_daily_activities", x => new { x.tenant_id, x.subject, x.day });
                });

            migrationBuilder.CreateTable(
                name: "dsh_session_summaries",
                schema: "plugin_kun_model_gateway",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    subject = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    parent_session_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    title = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: false),
                    cwd = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    run_mode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "default"),
                    runtime_host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "desktop"),
                    dsh_version = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false, defaultValue: ""),
                    turns = table.Column<int>(type: "integer", nullable: false),
                    steps = table.Column<int>(type: "integer", nullable: false),
                    tool_calls = table.Column<int>(type: "integer", nullable: false),
                    skill_loads = table.Column<int>(type: "integer", nullable: false),
                    compactions = table.Column<int>(type: "integer", nullable: false),
                    files_read = table.Column<int>(type: "integer", nullable: false),
                    files_written = table.Column<int>(type: "integer", nullable: false),
                    lines_added = table.Column<int>(type: "integer", nullable: false),
                    lines_removed = table.Column<int>(type: "integer", nullable: false),
                    commands_run = table.Column<int>(type: "integer", nullable: false),
                    commands_failed = table.Column<int>(type: "integer", nullable: false),
                    llm_ms = table.Column<long>(type: "bigint", nullable: false),
                    tool_ms = table.Column<long>(type: "bigint", nullable: false),
                    ttft_ms = table.Column<long>(type: "bigint", nullable: false),
                    decode_ms = table.Column<long>(type: "bigint", nullable: false),
                    total_tokens = table.Column<long>(type: "bigint", nullable: false),
                    cached_tokens = table.Column<long>(type: "bigint", nullable: false),
                    reasoning_tokens = table.Column<long>(type: "bigint", nullable: false),
                    total_credits = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    composition = table.Column<string>(type: "jsonb", nullable: false),
                    trajectory_steps = table.Column<string>(type: "jsonb", nullable: false),
                    workspace_items = table.Column<string>(type: "jsonb", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_active_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dsh_session_summaries", x => new { x.tenant_id, x.session_id });
                });

            migrationBuilder.CreateTable(
                name: "dsh_tool_invocations",
                schema: "plugin_kun_model_gateway",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    call_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    subject = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    day = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    turn_number = table.Column<int>(type: "integer", nullable: false),
                    step_number = table.Column<int>(type: "integer", nullable: false),
                    tool_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    source_kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    source_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    schema_tokens = table.Column<int>(type: "integer", nullable: false),
                    duration_ms = table.Column<int>(type: "integer", nullable: false),
                    is_error = table.Column<bool>(type: "boolean", nullable: false),
                    error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    summary_text = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dsh_tool_invocations", x => new { x.tenant_id, x.session_id, x.call_id });
                });

            migrationBuilder.CreateIndex(
                name: "ix_model_usage_events_tenant_id_day",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                columns: new[] { "tenant_id", "day" });

            migrationBuilder.CreateIndex(
                name: "ix_model_usage_events_tenant_id_session_id_occurred_at",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events",
                columns: new[] { "tenant_id", "session_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_credit_ledger_entries_tenant_id_session_id",
                schema: "plugin_kun_model_gateway",
                table: "credit_ledger_entries",
                columns: new[] { "tenant_id", "session_id" });

            migrationBuilder.CreateIndex(
                name: "ix_credit_ledger_entries_tenant_id_subject_day",
                schema: "plugin_kun_model_gateway",
                table: "credit_ledger_entries",
                columns: new[] { "tenant_id", "subject", "day" });

            migrationBuilder.CreateIndex(
                name: "ix_credit_ledger_entries_tenant_id_subject_occurred_at",
                schema: "plugin_kun_model_gateway",
                table: "credit_ledger_entries",
                columns: new[] { "tenant_id", "subject", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_dsh_member_daily_activities_subject_day",
                schema: "plugin_kun_model_gateway",
                table: "dsh_member_daily_activities",
                columns: new[] { "subject", "day" });

            migrationBuilder.CreateIndex(
                name: "ix_dsh_member_daily_activities_tenant_id_day",
                schema: "plugin_kun_model_gateway",
                table: "dsh_member_daily_activities",
                columns: new[] { "tenant_id", "day" });

            migrationBuilder.CreateIndex(
                name: "ix_dsh_session_summaries_tenant_id_parent_session_id",
                schema: "plugin_kun_model_gateway",
                table: "dsh_session_summaries",
                columns: new[] { "tenant_id", "parent_session_id" });

            migrationBuilder.CreateIndex(
                name: "ix_dsh_session_summaries_tenant_id_subject_last_active_at",
                schema: "plugin_kun_model_gateway",
                table: "dsh_session_summaries",
                columns: new[] { "tenant_id", "subject", "last_active_at" });

            migrationBuilder.CreateIndex(
                name: "ix_dsh_tool_invocations_tenant_id_day_source_kind_source_id",
                schema: "plugin_kun_model_gateway",
                table: "dsh_tool_invocations",
                columns: new[] { "tenant_id", "day", "source_kind", "source_id" });

            migrationBuilder.CreateIndex(
                name: "ix_dsh_tool_invocations_tenant_id_subject_day",
                schema: "plugin_kun_model_gateway",
                table: "dsh_tool_invocations",
                columns: new[] { "tenant_id", "subject", "day" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "credit_ledger_entries",
                schema: "plugin_kun_model_gateway");

            migrationBuilder.DropTable(
                name: "dsh_member_daily_activities",
                schema: "plugin_kun_model_gateway");

            migrationBuilder.DropTable(
                name: "dsh_session_summaries",
                schema: "plugin_kun_model_gateway");

            migrationBuilder.DropTable(
                name: "dsh_tool_invocations",
                schema: "plugin_kun_model_gateway");

            migrationBuilder.DropIndex(
                name: "ix_model_usage_events_tenant_id_day",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropIndex(
                name: "ix_model_usage_events_tenant_id_session_id_occurred_at",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "agent_role",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "cache_write_tokens",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "decode_ms",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "dsh_version",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "error_code",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "finish_reason",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "http_status",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "parent_session_id",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "reasoning_tokens",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "request_id",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "retry_count",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "run_mode",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "runtime_host",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "served_model",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "session_id",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "step_number",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "tools_count",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "ttft_ms",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");

            migrationBuilder.DropColumn(
                name: "turn_number",
                schema: "plugin_kun_model_gateway",
                table: "model_usage_events");
        }
    }
}
