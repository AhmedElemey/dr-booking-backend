using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Moonlight.Api.Infrastructure.Migrations;

// Used only on the isolated sandbox branch, through explicit SQL. No EF entities are mapped to this table.
[DbContext(typeof(MoonlightDbContext))]
[Migration("20261210184600_SandboxWhatsAppOtpBudget")]
public sealed class SandboxWhatsAppOtpBudget : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE sandbox_whatsapp_otp_daily (
            utc_day date PRIMARY KEY,
            attempts integer NOT NULL CHECK (attempts > 0)
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE sandbox_whatsapp_otp_daily;");
}
