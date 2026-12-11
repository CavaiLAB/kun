using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class MarketplaceCategoriesAndTags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "category",
                schema: "plugin_qian_identity",
                table: "marketplace_submissions",
                type: "character varying(48)",
                maxLength: 48,
                nullable: false,
                defaultValue: "docs-files");

            migrationBuilder.AddColumn<string>(
                name: "tags_json",
                schema: "plugin_qian_identity",
                table: "marketplace_submissions",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<string>(
                name: "category",
                schema: "plugin_qian_identity",
                table: "marketplace_packages",
                type: "character varying(48)",
                maxLength: 48,
                nullable: false,
                defaultValue: "docs-files");

            migrationBuilder.AddColumn<string>(
                name: "publisher",
                schema: "plugin_qian_identity",
                table: "marketplace_packages",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "企业自建");

            migrationBuilder.AddColumn<string>(
                name: "tags_json",
                schema: "plugin_qian_identity",
                table: "marketplace_packages",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "category",
                schema: "plugin_qian_identity",
                table: "marketplace_submissions");

            migrationBuilder.DropColumn(
                name: "tags_json",
                schema: "plugin_qian_identity",
                table: "marketplace_submissions");

            migrationBuilder.DropColumn(
                name: "category",
                schema: "plugin_qian_identity",
                table: "marketplace_packages");

            migrationBuilder.DropColumn(
                name: "publisher",
                schema: "plugin_qian_identity",
                table: "marketplace_packages");

            migrationBuilder.DropColumn(
                name: "tags_json",
                schema: "plugin_qian_identity",
                table: "marketplace_packages");
        }
    }
}
