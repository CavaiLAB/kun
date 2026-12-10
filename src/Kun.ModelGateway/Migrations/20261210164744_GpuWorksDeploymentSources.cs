using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.ModelGateway.Migrations
{
    /// <inheritdoc />
    internal partial class GpuWorksDeploymentSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "deployment_sources",
                schema: "plugin_qian_model_gateway",
                table: "upstreams",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "deployment_sources",
                schema: "plugin_qian_model_gateway",
                table: "upstreams");
        }
    }
}
