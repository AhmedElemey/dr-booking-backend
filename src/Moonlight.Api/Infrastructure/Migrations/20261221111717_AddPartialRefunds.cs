using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPartialRefunds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "refunded_egp",
                table: "payments",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "appointment_id",
                table: "payment_refunds",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "payment_allocation_id",
                table: "payment_refunds",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_payment_refunds_appointment_id",
                table: "payment_refunds",
                column: "appointment_id");

            // The refunds the clinic already recorded before these columns existed are filled in, so a payment's
            // RefundedEgp is what was really given back and each old refund names its visit: without this the report
            // would count the old refunds twice or not at all, and a partly refunded payment would read as untouched.
            migrationBuilder.Sql(
                """
                UPDATE payments p
                SET refunded_egp = s.total
                FROM (
                    SELECT payment_id, SUM(amount_egp) AS total
                    FROM payment_refunds
                    GROUP BY payment_id
                ) AS s
                WHERE s.payment_id = p.id;
                """);

            // A payment the provider refunded whole has no refund row to add up; it is fully given back by definition.
            migrationBuilder.Sql(
                """
                UPDATE payments
                SET refunded_egp = amount_egp
                WHERE status = 'Refunded' AND refunded_egp = 0;
                """);

            migrationBuilder.Sql(
                """
                UPDATE payment_refunds r
                SET appointment_id = p.appointment_id
                FROM payments p
                WHERE r.payment_id = p.id AND r.appointment_id IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_payment_refunds_appointment_id",
                table: "payment_refunds");

            migrationBuilder.DropColumn(
                name: "refunded_egp",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "appointment_id",
                table: "payment_refunds");

            migrationBuilder.DropColumn(
                name: "payment_allocation_id",
                table: "payment_refunds");
        }
    }
}
