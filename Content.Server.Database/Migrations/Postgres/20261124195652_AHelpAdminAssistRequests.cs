using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Content.Server.Database.Migrations.Postgres
{
    public partial class AHelpAdminAssistRequests : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "player_typing",
                table: "ahelp_ticket_request",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "summary_id",
                table: "ahelp_ticket_request",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "text",
                table: "ahelp_ticket_request",
                type: "text",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "player_typing",
                table: "ahelp_ticket_request");

            migrationBuilder.DropColumn(
                name: "summary_id",
                table: "ahelp_ticket_request");

            migrationBuilder.DropColumn(
                name: "text",
                table: "ahelp_ticket_request");
        }
    }
}
