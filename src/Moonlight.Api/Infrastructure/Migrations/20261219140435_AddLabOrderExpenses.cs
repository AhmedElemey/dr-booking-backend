using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddLabOrderExpenses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "lab_order_id",
                table: "clinic_expenses",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_clinic_expenses_lab_order_id",
                table: "clinic_expenses",
                column: "lab_order_id",
                unique: true,
                filter: "lab_order_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_clinic_expenses_lab_order_id",
                table: "clinic_expenses");

            migrationBuilder.DropColumn(
                name: "lab_order_id",
                table: "clinic_expenses");
        }
    }
}
