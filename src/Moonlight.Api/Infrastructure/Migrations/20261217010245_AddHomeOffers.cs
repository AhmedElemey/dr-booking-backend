using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddHomeOffers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "home_offers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    coupon_id = table.Column<Guid>(type: "uuid", nullable: false),
                    clinic_id = table.Column<Guid>(type: "uuid", nullable: true),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    starts_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ends_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    banner_url = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    decided_by = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    decided_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_home_offers", x => x.id);
                    table.ForeignKey(
                        name: "fk_home_offers_clinics_clinic_id",
                        column: x => x.clinic_id,
                        principalTable: "clinics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_home_offers_coupons_coupon_id",
                        column: x => x.coupon_id,
                        principalTable: "coupons",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_home_offers_clinic_id",
                table: "home_offers",
                column: "clinic_id");

            migrationBuilder.CreateIndex(
                name: "ix_home_offers_coupon_id",
                table: "home_offers",
                column: "coupon_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_home_offers_state_sort_order",
                table: "home_offers",
                columns: new[] { "state", "sort_order" });

            // The offers on the home screen today stay there: every public, active coupon that has not ended becomes an
            // approved placement, numbered in the order the home screen used to sort by (last day, then code), so the
            // section looks the same on deploy day. A coupon a clinic publishes after this waits for the console.
            migrationBuilder.Sql(
                """
                INSERT INTO home_offers (id, coupon_id, clinic_id, state, sort_order, starts_at, ends_at, banner_url, created_at, decided_by, decided_at)
                SELECT gen_random_uuid(), c.id, c.clinic_id, 'Approved',
                       (row_number() OVER (ORDER BY c.valid_to, c.code) * 10)::int,
                       NULL, NULL, NULL, now(), 'migration', now()
                FROM coupons c
                WHERE c.clinic_id IS NOT NULL AND c.is_public AND c.is_active AND c.valid_to >= current_date
                ON CONFLICT (coupon_id) DO NOTHING;
                """);

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "home_offers");
        }
    }
}
