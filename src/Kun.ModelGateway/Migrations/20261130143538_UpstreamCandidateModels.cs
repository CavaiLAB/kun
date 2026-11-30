using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.ModelGateway.Migrations
{
    /// <inheritdoc />
    internal partial class UpstreamCandidateModels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "candidate_models",
                schema: "plugin_qian_model_gateway",
                table: "upstreams",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "candidate_models",
                schema: "plugin_qian_model_gateway",
                table: "upstreams");
        }
    }
}
