using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDoctorVerification : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "doctor_verification_requests",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    clinic_id = table.Column<Guid>(type: "uuid", nullable: false),
                    doctor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    doctor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    syndicate_number = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    card_file_key = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    card_content_type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    card_file_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    card_bytes = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    submitted_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    submitted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    reviewed_by_platform_admin_id = table.Column<Guid>(type: "uuid", nullable: true),
                    reviewed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    reject_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_doctor_verification_requests", x => x.id);
                    table.ForeignKey(
                        name: "fk_doctor_verification_requests_clinics_clinic_id",
                        column: x => x.clinic_id,
                        principalTable: "clinics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_doctor_verification_requests_doctors_doctor_id",
                        column: x => x.doctor_id,
                        principalTable: "doctors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_doctor_verification_requests_users_doctor_user_id",
                        column: x => x.doctor_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_doctor_verification_requests_users_reviewed_by_platform_adm",
                        column: x => x.reviewed_by_platform_admin_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_doctor_verification_requests_users_submitted_by_user_id",
                        column: x => x.submitted_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_doctor_verification_requests_clinic_id",
                table: "doctor_verification_requests",
                column: "clinic_id");

            migrationBuilder.CreateIndex(
                name: "ix_doctor_verification_requests_doctor_id",
                table: "doctor_verification_requests",
                column: "doctor_id");

            migrationBuilder.CreateIndex(
                name: "ix_doctor_verification_requests_doctor_status",
                table: "doctor_verification_requests",
                columns: new[] { "doctor_user_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_doctor_verification_requests_reviewed_by_platform_admin_id",
                table: "doctor_verification_requests",
                column: "reviewed_by_platform_admin_id");

            migrationBuilder.CreateIndex(
                name: "ix_doctor_verification_requests_submitted_by_user_id",
                table: "doctor_verification_requests",
                column: "submitted_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ux_doctor_verification_requests_pending",
                table: "doctor_verification_requests",
                column: "doctor_user_id",
                unique: true,
                filter: "status = 'Pending'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "doctor_verification_requests");
        }
    }
}
