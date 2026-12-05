using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ZeroDepositAmounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Online payment is off for the whole platform, so no clinic asks for a deposit any more: the stored amounts
            // are cleared. The column and the deposit payment kind stay in place for when a clinic gets its own Paymob
            // account.
            migrationBuilder.Sql("UPDATE clinics SET deposit_amount_egp = NULL WHERE deposit_amount_egp IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The cleared amounts are not restored: they were never in force after this migration, and the column keeps
            // its shape so a rollback needs no data change.
        }
    }
}
