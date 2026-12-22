using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RestrictMoneyForeignKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_appointments_slots_slot_id",
                table: "appointments");

            migrationBuilder.DropForeignKey(
                name: "fk_payment_allocations_appointments_appointment_id",
                table: "payment_allocations");

            migrationBuilder.DropForeignKey(
                name: "fk_payment_allocations_payments_payment_id",
                table: "payment_allocations");

            migrationBuilder.DropForeignKey(
                name: "fk_payment_refunds_payments_payment_id",
                table: "payment_refunds");

            migrationBuilder.DropForeignKey(
                name: "fk_payments_appointments_appointment_id",
                table: "payments");

            migrationBuilder.DropForeignKey(
                name: "fk_treatment_plan_payments_treatment_plan_installments_install",
                table: "treatment_plan_payments");

            migrationBuilder.DropForeignKey(
                name: "fk_payment_allocations_treatment_plan_installments_installment",
                table: "payment_allocations");

            migrationBuilder.AddForeignKey(
                name: "fk_appointments_slots_slot_id",
                table: "appointments",
                column: "slot_id",
                principalTable: "slots",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_payment_allocations_appointments_appointment_id",
                table: "payment_allocations",
                column: "appointment_id",
                principalTable: "appointments",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_payment_allocations_payments_payment_id",
                table: "payment_allocations",
                column: "payment_id",
                principalTable: "payments",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_payment_refunds_payments_payment_id",
                table: "payment_refunds",
                column: "payment_id",
                principalTable: "payments",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_payments_appointments_appointment_id",
                table: "payments",
                column: "appointment_id",
                principalTable: "appointments",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_treatment_plan_payments_treatment_plan_installments_install",
                table: "treatment_plan_payments",
                column: "installment_id",
                principalTable: "treatment_plan_installments",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_payment_allocations_treatment_plan_installments_installment",
                table: "payment_allocations",
                column: "installment_id",
                principalTable: "treatment_plan_installments",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_appointments_slots_slot_id",
                table: "appointments");

            migrationBuilder.DropForeignKey(
                name: "fk_payment_allocations_appointments_appointment_id",
                table: "payment_allocations");

            migrationBuilder.DropForeignKey(
                name: "fk_payment_allocations_payments_payment_id",
                table: "payment_allocations");

            migrationBuilder.DropForeignKey(
                name: "fk_payment_refunds_payments_payment_id",
                table: "payment_refunds");

            migrationBuilder.DropForeignKey(
                name: "fk_payments_appointments_appointment_id",
                table: "payments");

            migrationBuilder.DropForeignKey(
                name: "fk_treatment_plan_payments_treatment_plan_installments_install",
                table: "treatment_plan_payments");

            migrationBuilder.DropForeignKey(
                name: "fk_payment_allocations_treatment_plan_installments_installment",
                table: "payment_allocations");

            migrationBuilder.AddForeignKey(
                name: "fk_appointments_slots_slot_id",
                table: "appointments",
                column: "slot_id",
                principalTable: "slots",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_payment_allocations_appointments_appointment_id",
                table: "payment_allocations",
                column: "appointment_id",
                principalTable: "appointments",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_payment_allocations_payments_payment_id",
                table: "payment_allocations",
                column: "payment_id",
                principalTable: "payments",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_payment_refunds_payments_payment_id",
                table: "payment_refunds",
                column: "payment_id",
                principalTable: "payments",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_payments_appointments_appointment_id",
                table: "payments",
                column: "appointment_id",
                principalTable: "appointments",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_treatment_plan_payments_treatment_plan_installments_install",
                table: "treatment_plan_payments",
                column: "installment_id",
                principalTable: "treatment_plan_installments",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_payment_allocations_treatment_plan_installments_installment",
                table: "payment_allocations",
                column: "installment_id",
                principalTable: "treatment_plan_installments",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
