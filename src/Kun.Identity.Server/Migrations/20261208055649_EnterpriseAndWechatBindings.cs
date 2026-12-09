using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class EnterpriseAndWechatBindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "enterprise_profile_config",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    document = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_enterprise_profile_config", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "wechat_bindings",
                schema: "plugin_qian_identity",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    app_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    open_id_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    phone_identifier_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_wechat_bindings", x => x.id);
                    table.ForeignKey(
                        name: "FK_wechat_bindings_person_identifiers_phone_identifier_id",
                        column: x => x.phone_identifier_id,
                        principalSchema: "plugin_qian_identity",
                        principalTable: "person_identifiers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_wechat_bindings_persons_person_id",
                        column: x => x.person_id,
                        principalSchema: "plugin_qian_identity",
                        principalTable: "persons",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                schema: "plugin_qian_identity",
                table: "enterprise_profile_config",
                columns: new[] { "id", "document", "revision" },
                values: new object[] { 1, "{}", 0L });

            migrationBuilder.CreateIndex(
                name: "ix_wechat_bindings_app_id_open_id_hash",
                schema: "plugin_qian_identity",
                table: "wechat_bindings",
                columns: new[] { "app_id", "open_id_hash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_wechat_bindings_person_id",
                schema: "plugin_qian_identity",
                table: "wechat_bindings",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "ix_wechat_bindings_phone_identifier_id",
                schema: "plugin_qian_identity",
                table: "wechat_bindings",
                column: "phone_identifier_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "enterprise_profile_config",
                schema: "plugin_qian_identity");

            migrationBuilder.DropTable(
                name: "wechat_bindings",
                schema: "plugin_qian_identity");
        }
    }
}
