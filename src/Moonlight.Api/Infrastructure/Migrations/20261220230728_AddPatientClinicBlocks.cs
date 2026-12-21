using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPatientClinicBlocks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "patient_clinic_blocks",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    clinic_id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    source = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    blocked_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    blocked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    revoked_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    revoked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    revoke_note = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_patient_clinic_blocks", x => x.id);
                    table.ForeignKey(
                        name: "fk_patient_clinic_blocks_clinics_clinic_id",
                        column: x => x.clinic_id,
                        principalTable: "clinics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_patient_clinic_blocks_users_blocked_by_user_id",
                        column: x => x.blocked_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_patient_clinic_blocks_users_patient_user_id",
                        column: x => x.patient_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_patient_clinic_blocks_users_revoked_by_user_id",
                        column: x => x.revoked_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_patient_clinic_blocks_active",
                table: "patient_clinic_blocks",
                columns: new[] { "clinic_id", "patient_user_id", "is_active" });

            migrationBuilder.CreateIndex(
                name: "ix_patient_clinic_blocks_blocked_by_user_id",
                table: "patient_clinic_blocks",
                column: "blocked_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_patient_clinic_blocks_patient_user_id",
                table: "patient_clinic_blocks",
                column: "patient_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_patient_clinic_blocks_revoked_by_user_id",
                table: "patient_clinic_blocks",
                column: "revoked_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ux_patient_clinic_blocks_clinic_patient",
                table: "patient_clinic_blocks",
                columns: new[] { "clinic_id", "patient_user_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "patient_clinic_blocks");
        }
    }
}
