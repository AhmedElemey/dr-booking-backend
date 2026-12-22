using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <summary>
    /// A coupon can be limited to a first booking (Ahmed, Dec 22, 2026). The column defaults to false, so every code that
    /// exists today keeps working for everybody, WELCOME10 included, until he turns the condition on.
    /// </summary>
    public partial class AddCouponFirstBookingOnly : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "first_booking_only",
                table: "coupons",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "first_booking_only",
                table: "coupons");
        }
    }
}
