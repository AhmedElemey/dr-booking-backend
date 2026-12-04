using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CouponCodeUniquePerClinic : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_coupons_clinic_id",
                table: "coupons");

            migrationBuilder.DropIndex(
                name: "ix_coupons_code",
                table: "coupons");

            migrationBuilder.CreateIndex(
                name: "ix_coupons_clinic_id_code",
                table: "coupons",
                columns: new[] { "clinic_id", "code" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_coupons_clinic_id_code",
                table: "coupons");

            migrationBuilder.CreateIndex(
                name: "ix_coupons_clinic_id",
                table: "coupons",
                column: "clinic_id");

            migrationBuilder.CreateIndex(
                name: "ix_coupons_code",
                table: "coupons",
                column: "code",
                unique: true);
        }
    }
}
