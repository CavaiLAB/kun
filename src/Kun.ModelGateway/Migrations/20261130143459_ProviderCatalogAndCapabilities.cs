using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.ModelGateway.Migrations
{
    /// <inheritdoc />
    internal partial class ProviderCatalogAndCapabilities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "catalog_id",
                schema: "plugin_qian_model_gateway",
                table: "upstreams",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "probe",
                schema: "plugin_qian_model_gateway",
                table: "upstreams",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "probe_binding",
                schema: "plugin_qian_model_gateway",
                table: "upstreams",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "capabilities",
                schema: "plugin_qian_model_gateway",
                table: "models",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "catalog_id",
                schema: "plugin_qian_model_gateway",
                table: "upstreams");

            migrationBuilder.DropColumn(
                name: "probe",
                schema: "plugin_qian_model_gateway",
                table: "upstreams");

            migrationBuilder.DropColumn(
                name: "probe_binding",
                schema: "plugin_qian_model_gateway",
                table: "upstreams");

            migrationBuilder.DropColumn(
                name: "capabilities",
                schema: "plugin_qian_model_gateway",
                table: "models");
        }
    }
}
