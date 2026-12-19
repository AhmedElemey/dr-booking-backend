using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ToothEntryProcedurePrice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The clinic's price-list line a tooth entry is billed as, and what it cost when the entry was written.
            // The price is a snapshot: a later change to the price list never rewrites an old entry.
            migrationBuilder.AddColumn<Guid>(
                name: "procedure_id",
                table: "tooth_entries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "price_egp",
                table: "tooth_entries",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "procedure_id",
                table: "tooth_entries");

            migrationBuilder.DropColumn(
                name: "price_egp",
                table: "tooth_entries");
        }
    }
}
