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
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "marking_layer_order", table: "profile");
    }
}
