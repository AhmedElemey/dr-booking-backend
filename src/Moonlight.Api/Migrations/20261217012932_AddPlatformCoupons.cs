using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformCoupons : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "applies_to_all_clinics",
                table: "coupons",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "funding",
                table: "coupons",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                // Every coupon that exists today is the clinic's own, so the rows already in the table read as Clinic.
                defaultValue: "Clinic");

            migrationBuilder.AddColumn<string>(
                name: "funding",
                table: "coupon_redemptions",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                // A redemption made before this column existed was a clinic coupon's use.
                defaultValue: "Clinic");

            migrationBuilder.CreateTable(
                name: "coupon_clinics",
                columns: table => new
                {
                    coupon_id = table.Column<Guid>(type: "uuid", nullable: false),
                    clinic_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_coupon_clinics", x => new { x.coupon_id, x.clinic_id });
                    table.ForeignKey(
                        name: "fk_coupon_clinics_clinics_clinic_id",
                        column: x => x.clinic_id,
                        principalTable: "clinics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_coupon_clinics_coupons_coupon_id",
                        column: x => x.coupon_id,
                        principalTable: "coupons",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_coupon_clinics_clinic_id",
                table: "coupon_clinics",
                column: "clinic_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "coupon_clinics");

            migrationBuilder.DropColumn(
                name: "applies_to_all_clinics",
                table: "coupons");

            migrationBuilder.DropColumn(
                name: "funding",
                table: "coupons");

            migrationBuilder.DropColumn(
                name: "funding",
                table: "coupon_redemptions");
        }
    }
}
