using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PlatformCouponFundingAndScope : Migration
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
                defaultValue: "Clinic");

            migrationBuilder.AddColumn<string>(
                name: "funding",
                table: "coupon_redemptions",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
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

            // A coupon with no clinic used to mean "this one is not offered to anyone any more". That shape is the
            // platform's own coupon now, so the rows already there are switched off first: they must not surface in the
            // console as platform campaigns, and two of them sharing a code would make the unique index below fail, which
            // would leave the deployed instance unable to start.
            migrationBuilder.Sql(
                """
                UPDATE coupons SET is_active = false WHERE clinic_id IS NULL;

                WITH ranked AS (
                    SELECT id, code, row_number() OVER (PARTITION BY code ORDER BY created_at, id) AS place
                    FROM coupons
                    WHERE clinic_id IS NULL
                )
                UPDATE coupons AS c
                SET code = left(r.code, 15) || '-' || left(r.id::text, 4)
                FROM ranked AS r
                WHERE c.id = r.id AND r.place > 1;
                """);

            migrationBuilder.CreateIndex(
                name: "ix_coupons_code",
                table: "coupons",
                column: "code",
                unique: true,
                filter: "clinic_id IS NULL");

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

            migrationBuilder.DropIndex(
                name: "ix_coupons_code",
                table: "coupons");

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
