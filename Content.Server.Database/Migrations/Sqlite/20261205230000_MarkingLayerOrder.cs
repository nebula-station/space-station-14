using Microsoft.EntityFrameworkCore.Migrations;

namespace Content.Server.Database.Migrations.Sqlite;

public partial class MarkingLayerOrder : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "marking_layer_order",
            table: "profile",
            type: "TEXT",
            nullable: true);

        migrationBuilder.Sql("""
                UPDATE profile
                SET marking_layer_order = json_extract(CAST(organ_markings AS TEXT), '$."$markingLayerOrder"'),
                    organ_markings = CAST(json_remove(CAST(organ_markings AS TEXT), '$."$markingLayerOrder"') AS BLOB)
                WHERE CASE WHEN json_valid(CAST(organ_markings AS TEXT))
                    THEN json_type(CAST(organ_markings AS TEXT), '$."$markingLayerOrder"') = 'array'
                    ELSE 0 END;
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
