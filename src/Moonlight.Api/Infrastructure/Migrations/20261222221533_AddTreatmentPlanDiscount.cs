using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTreatmentPlanDiscount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "discount_amount_egp",
                table: "treatment_plans",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<DateTime>(
                name: "discount_at",
                table: "treatment_plans",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "discount_by_user_id",
                table: "treatment_plans",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "discount_percent",
                table: "treatment_plans",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "discount_reason",
                table: "treatment_plans",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "discount_egp",
                table: "treatment_plan_installments",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "max_plan_discount_percent",
                table: "clinics",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: false,
                defaultValue: 20m);

            migrationBuilder.CreateIndex(
                name: "ix_treatment_plans_discount_by_user_id",
                table: "treatment_plans",
                column: "discount_by_user_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_treatment_plans_discount",
                table: "treatment_plans",
                sql: "discount_amount_egp >= 0 AND (discount_percent IS NULL OR discount_percent BETWEEN 0 AND 50)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_clinics_max_plan_discount_percent",
                table: "clinics",
                sql: "max_plan_discount_percent BETWEEN 0 AND 50");

            migrationBuilder.AddForeignKey(
                name: "fk_treatment_plans_users_discount_by_user_id",
                table: "treatment_plans",
                column: "discount_by_user_id",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_treatment_plans_users_discount_by_user_id",
                table: "treatment_plans");

            migrationBuilder.DropIndex(
                name: "ix_treatment_plans_discount_by_user_id",
                table: "treatment_plans");

            migrationBuilder.DropCheckConstraint(
                name: "ck_treatment_plans_discount",
                table: "treatment_plans");

            migrationBuilder.DropCheckConstraint(
                name: "ck_clinics_max_plan_discount_percent",
                table: "clinics");

            migrationBuilder.DropColumn(
                name: "discount_amount_egp",
                table: "treatment_plans");

            migrationBuilder.DropColumn(
                name: "discount_at",
                table: "treatment_plans");

            migrationBuilder.DropColumn(
                name: "discount_by_user_id",
                table: "treatment_plans");

            migrationBuilder.DropColumn(
                name: "discount_percent",
                table: "treatment_plans");

            migrationBuilder.DropColumn(
                name: "discount_reason",
                table: "treatment_plans");

            migrationBuilder.DropColumn(
                name: "discount_egp",
                table: "treatment_plan_installments");

            migrationBuilder.DropColumn(
                name: "max_plan_discount_percent",
                table: "clinics");
        }
    }
}
