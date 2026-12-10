using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class McpDualModeAndApiToMcp : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "api_spec_json",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors",
                type: "jsonb",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<string>(
                name: "config_json",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors",
                type: "jsonb",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<string>(
                name: "deployment_mode",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors",
                type: "character varying(24)",
                maxLength: 24,
                nullable: false,
                defaultValue: "direct");

            migrationBuilder.AddColumn<string>(
                name: "install_kind",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors",
                type: "character varying(24)",
                maxLength: 24,
                nullable: false,
                defaultValue: "http");

            migrationBuilder.AddColumn<string>(
                name: "protected_secret_bundle",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "secret_bundle_ref",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "api_spec_json",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors");

            migrationBuilder.DropColumn(
                name: "config_json",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors");

            migrationBuilder.DropColumn(
                name: "deployment_mode",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors");

            migrationBuilder.DropColumn(
                name: "install_kind",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors");

            migrationBuilder.DropColumn(
                name: "protected_secret_bundle",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors");

            migrationBuilder.DropColumn(
                name: "secret_bundle_ref",
                schema: "plugin_qian_identity",
                table: "mcp_managed_connectors");
        }
    }
}
