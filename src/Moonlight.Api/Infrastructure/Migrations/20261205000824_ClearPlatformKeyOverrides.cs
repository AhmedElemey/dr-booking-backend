using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ClearPlatformKeyOverrides : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Platform keys answer for the whole deployment. An override saved before they became platform keys is removed.
            migrationBuilder.Sql(
                "DELETE FROM clinic_feature_overrides WHERE lower(key) IN ('mobileapp', 'website', 'guestbrowsing', 'englishlanguage', 'whatsappotp', 'familyaccounts');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
