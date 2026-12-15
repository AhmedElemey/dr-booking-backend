using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <summary>
    /// The switches live in one place now: clinic.config.json is the platform default and clinic_feature_overrides is a
    /// clinic's own. The console pull that kept a copy of the deployment-wide switches in this table is gone with the
    /// Console:* settings, and the row it held only mirrored the console's own state, so the table goes too.
    /// </summary>
    public partial class DropFeatureState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "feature_state");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "feature_state",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    features = table.Column<string>(type: "jsonb", nullable: false),
                    console_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_feature_state", x => x.id);
                    table.CheckConstraint("ck_feature_state_singleton", "id = 1");
                });
        }
    }
}
