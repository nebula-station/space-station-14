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
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "marking_layer_order", table: "profile");
    }
}
