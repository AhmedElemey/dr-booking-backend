using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ClinicSignupRequest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "clinic_signup_requests",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    doctor_name_ar = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    doctor_name_en = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    phone = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    specialty_id = table.Column<Guid>(type: "uuid", nullable: false),
                    clinic_name_ar = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    clinic_name_en = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    governorate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    city_id = table.Column<Guid>(type: "uuid", nullable: false),
                    syndicate_number = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    reject_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    decided_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    decided_by_admin_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_clinic_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_clinic_signup_requests", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_clinic_signup_requests_created_at",
                table: "clinic_signup_requests",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_clinic_signup_requests_phone",
                table: "clinic_signup_requests",
                column: "phone",
                unique: true,
                filter: "status = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "ix_clinic_signup_requests_status",
                table: "clinic_signup_requests",
                column: "status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "clinic_signup_requests");
        }
    }
}
