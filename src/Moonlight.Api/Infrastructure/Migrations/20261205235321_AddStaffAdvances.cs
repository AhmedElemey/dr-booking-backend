using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddStaffAdvances : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "staff_advances",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    clinic_id = table.Column<Guid>(type: "uuid", nullable: false),
                    staff_member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    amount_egp = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    given_on = table.Column<DateOnly>(type: "date", nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    cancelled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    cancelled_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    cancelled_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_advances", x => x.id);
                    table.CheckConstraint("ck_staff_advances_amount", "amount_egp > 0");
                    table.ForeignKey(
                        name: "fk_staff_advances_staff_members_staff_member_id",
                        column: x => x.staff_member_id,
                        principalTable: "staff_members",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "staff_advance_repayments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    clinic_id = table.Column<Guid>(type: "uuid", nullable: false),
                    staff_member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    staff_advance_id = table.Column<Guid>(type: "uuid", nullable: false),
                    amount_egp = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    payslip_id = table.Column<Guid>(type: "uuid", nullable: true),
                    taken_on = table.Column<DateOnly>(type: "date", nullable: false),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_advance_repayments", x => x.id);
                    table.CheckConstraint("ck_staff_advance_repayments_amount", "amount_egp > 0");
                    table.ForeignKey(
                        name: "fk_staff_advance_repayments_staff_advances_staff_advance_id",
                        column: x => x.staff_advance_id,
                        principalTable: "staff_advances",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_staff_advance_repayments_clinic_id_taken_on",
                table: "staff_advance_repayments",
                columns: new[] { "clinic_id", "taken_on" });

            migrationBuilder.CreateIndex(
                name: "ix_staff_advance_repayments_staff_advance_id_taken_on",
                table: "staff_advance_repayments",
                columns: new[] { "staff_advance_id", "taken_on" });

            migrationBuilder.CreateIndex(
                name: "ix_staff_advances_clinic_id_given_on",
                table: "staff_advances",
                columns: new[] { "clinic_id", "given_on" });

            migrationBuilder.CreateIndex(
                name: "ix_staff_advances_staff_member_id_status",
                table: "staff_advances",
                columns: new[] { "staff_member_id", "status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "staff_advance_repayments");

            migrationBuilder.DropTable(
                name: "staff_advances");
        }
    }
}
