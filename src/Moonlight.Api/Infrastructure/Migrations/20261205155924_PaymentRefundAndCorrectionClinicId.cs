using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <summary>
    /// A refund and a status correction carry the clinic they belong to, so the global query filters cover them like the
    /// rows they hang from. Existing rows are backfilled from their payment or their appointment before the column is
    /// made required, so no row is left pointing at no clinic.
    /// </summary>
    public partial class PaymentRefundAndCorrectionClinicId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "clinic_id",
                table: "payment_refunds",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "clinic_id",
                table: "appointment_status_corrections",
                type: "uuid",
                nullable: true);

            // The payment already knows its clinic; the correction's appointment does.
            migrationBuilder.Sql(
                """
                UPDATE payment_refunds r
                SET clinic_id = p.clinic_id
                FROM payments p
                WHERE p.id = r.payment_id;

                UPDATE appointment_status_corrections c
                SET clinic_id = a.clinic_id
                FROM appointments a
                WHERE a.id = c.appointment_id;
                """);

            migrationBuilder.AlterColumn<Guid>(
                name: "clinic_id",
                table: "payment_refunds",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "clinic_id",
                table: "appointment_status_corrections",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_payment_refunds_clinic_id",
                table: "payment_refunds",
                column: "clinic_id");

            migrationBuilder.CreateIndex(
                name: "ix_appointment_status_corrections_clinic_id",
                table: "appointment_status_corrections",
                column: "clinic_id");

            migrationBuilder.AddForeignKey(
                name: "fk_appointment_status_corrections_clinics_clinic_id",
                table: "appointment_status_corrections",
                column: "clinic_id",
                principalTable: "clinics",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_payment_refunds_clinics_clinic_id",
                table: "payment_refunds",
                column: "clinic_id",
                principalTable: "clinics",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_appointment_status_corrections_clinics_clinic_id",
                table: "appointment_status_corrections");

            migrationBuilder.DropForeignKey(
                name: "fk_payment_refunds_clinics_clinic_id",
                table: "payment_refunds");

            migrationBuilder.DropIndex(
                name: "ix_payment_refunds_clinic_id",
                table: "payment_refunds");

            migrationBuilder.DropIndex(
                name: "ix_appointment_status_corrections_clinic_id",
                table: "appointment_status_corrections");

            migrationBuilder.DropColumn(
                name: "clinic_id",
                table: "payment_refunds");

            migrationBuilder.DropColumn(
                name: "clinic_id",
                table: "appointment_status_corrections");
        }
    }
}
