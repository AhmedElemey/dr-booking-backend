using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddExpenseReceipts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "receipt_bytes",
                table: "clinic_expenses",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "receipt_content_type",
                table: "clinic_expenses",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "receipt_file",
                table: "clinic_expenses",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "receipt_file_name",
                table: "clinic_expenses",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "receipt_uploaded_at",
                table: "clinic_expenses",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "receipt_bytes",
                table: "clinic_expenses");

            migrationBuilder.DropColumn(
                name: "receipt_content_type",
                table: "clinic_expenses");

            migrationBuilder.DropColumn(
                name: "receipt_file",
                table: "clinic_expenses");

            migrationBuilder.DropColumn(
                name: "receipt_file_name",
                table: "clinic_expenses");

            migrationBuilder.DropColumn(
                name: "receipt_uploaded_at",
                table: "clinic_expenses");
        }
    }
}
