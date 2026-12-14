using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kun.Identity.Server.Migrations
{
    /// <inheritdoc />
    internal partial class BindDefaultEnterprise : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "enterprise_binding",
                schema: "plugin_kun_identity",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    enterprise_id = table.Column<Guid>(type: "uuid", nullable: false),
                    operator_id = table.Column<Guid>(type: "uuid", nullable: false),
                    membership_id = table.Column<Guid>(type: "uuid", nullable: false),
                    step = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_enterprise_binding", x => x.id);
                    table.CheckConstraint("binding_checkpoint", "step BETWEEN 1 AND 3");
                    table.CheckConstraint("binding_singleton", "id = 1");
                });
            migrationBuilder.Sql("""
                CREATE FUNCTION plugin_kun_identity.guard_enterprise_binding() RETURNS trigger
                LANGUAGE plpgsql AS $guard$
                BEGIN
                  IF TG_OP = 'DELETE' OR NEW.enterprise_id <> OLD.enterprise_id
                     OR NEW.operator_id <> OLD.operator_id OR NEW.membership_id <> OLD.membership_id
                     OR NEW.step <> OLD.step + 1 THEN
                    RAISE EXCEPTION 'immutable enterprise binding' USING ERRCODE = '23514';
                  END IF;
                  RETURN NEW;
                END $guard$;
                CREATE TRIGGER guard_enterprise_binding BEFORE UPDATE OR DELETE
                  ON plugin_kun_identity.enterprise_binding FOR EACH ROW
                  EXECUTE FUNCTION plugin_kun_identity.guard_enterprise_binding();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "enterprise_binding",
                schema: "plugin_kun_identity");
            migrationBuilder.Sql("DROP FUNCTION plugin_kun_identity.guard_enterprise_binding()");
        }
    }
}
