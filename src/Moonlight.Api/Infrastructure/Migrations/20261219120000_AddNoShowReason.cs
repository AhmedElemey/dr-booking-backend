using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddNoShowReason : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Why the patient did not turn up, kept on the visit itself: the desk's picklist answer and its own words.
            // Both are nullable because every visit already in the database was closed without one, and a client that
            // sends nothing still closes a visit as before.
            migrationBuilder.AddColumn<string>(
                name: "no_show_reason",
                table: "appointments",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "no_show_note",
                table: "appointments",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "no_show_reason",
                table: "appointments");

            migrationBuilder.DropColumn(
                name: "no_show_note",
                table: "appointments");
        }
    }
}
