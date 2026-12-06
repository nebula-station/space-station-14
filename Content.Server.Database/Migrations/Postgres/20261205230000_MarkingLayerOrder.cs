using Microsoft.EntityFrameworkCore.Migrations;

namespace Content.Server.Database.Migrations.Postgres;

public partial class MarkingLayerOrder : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "marking_layer_order",
            table: "profile",
            type: "text",
            nullable: true);

        migrationBuilder.Sql("""
                UPDATE profile
                SET marking_layer_order = (organ_markings -> '$markingLayerOrder')::text,
                    organ_markings = organ_markings - '$markingLayerOrder'
                WHERE jsonb_typeof(organ_markings -> '$markingLayerOrder') = 'array';
            """);

        migrationBuilder.Sql("""
                CREATE TABLE IF NOT EXISTS profile_marking_layer_order_backup (
                    profile_id integer PRIMARY KEY,
                    preference_id integer NOT NULL,
                    slot integer NOT NULL,
                    marking_layer_order text NOT NULL
                );

                UPDATE profile
                SET marking_layer_order = backup.marking_layer_order
                FROM profile_marking_layer_order_backup AS backup
                WHERE profile.profile_id = backup.profile_id
                    AND profile.preference_id = backup.preference_id
                    AND profile.slot = backup.slot
                    AND profile.marking_layer_order IS NULL;

                DROP TABLE profile_marking_layer_order_backup;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
                CREATE TABLE profile_marking_layer_order_backup AS
                SELECT profile_id, preference_id, slot, marking_layer_order
                FROM profile
                WHERE marking_layer_order IS NOT NULL;
            """);

        migrationBuilder.DropColumn(name: "marking_layer_order", table: "profile");
    }
}
