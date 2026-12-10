using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Authorization.Rbac.Migrations
{
    /// <inheritdoc />
    internal partial class PlatformRolePermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "platform_permissions",
                schema: "plugin_qian_authz",
                table: "roles",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "platform_permissions",
                schema: "plugin_qian_authz",
                table: "roles");
        }
    }
}
