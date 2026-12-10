using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.ModelGateway.Migrations
{
    /// <inheritdoc />
    internal partial class OnlineUpstreamApiKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "api_keys",
                schema: "plugin_qian_model_gateway",
                table: "upstreams",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "connection_mode",
                schema: "plugin_qian_model_gateway",
                table: "upstreams",
                type: "text",
                nullable: false,
                defaultValue: "public");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "api_keys",
                schema: "plugin_qian_model_gateway",
                table: "upstreams");

            migrationBuilder.DropColumn(
                name: "connection_mode",
                schema: "plugin_qian_model_gateway",
                table: "upstreams");
        }
    }
}
