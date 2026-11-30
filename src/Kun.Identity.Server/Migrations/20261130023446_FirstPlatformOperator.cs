using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class FirstPlatformOperator : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "first_operator",
                schema: "plugin_qian_identity",
                table: "persons",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "ix_persons_first_operator",
                schema: "plugin_qian_identity",
                table: "persons",
                column: "first_operator",
                unique: true,
                filter: "first_operator");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_persons_first_operator",
                schema: "plugin_qian_identity",
                table: "persons");

            migrationBuilder.DropColumn(
                name: "first_operator",
                schema: "plugin_qian_identity",
                table: "persons");
        }
    }
}
