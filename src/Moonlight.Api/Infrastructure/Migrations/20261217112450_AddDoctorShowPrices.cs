using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDoctorShowPrices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "show_prices",
                table: "doctors",
                type: "boolean",
                nullable: false,
                // Every doctor who is already on the platform keeps showing his prices: hiding them is the doctor's
                // own choice, made after this column exists.
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "show_prices",
                table: "doctors");
        }
    }
}
