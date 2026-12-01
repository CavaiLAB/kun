using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class ClientSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "authorization_id",
                schema: "plugin_qian_identity",
                table: "sessions",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "origin_session_id",
                schema: "plugin_qian_identity",
                table: "sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_sessions_client_authorization",
                schema: "plugin_qian_identity",
                table: "sessions",
                column: "authorization_id",
                filter: "authorization_id IS NOT NULL AND revoked_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_sessions_client_authorization",
                schema: "plugin_qian_identity",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "authorization_id",
                schema: "plugin_qian_identity",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "origin_session_id",
                schema: "plugin_qian_identity",
                table: "sessions");
        }
    }
}
