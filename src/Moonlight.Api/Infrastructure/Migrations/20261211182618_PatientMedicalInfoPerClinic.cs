using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PatientMedicalInfoPerClinic : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_medical_info_member",
                table: "patient_medical_infos");

            migrationBuilder.DropIndex(
                name: "ux_medical_info_self",
                table: "patient_medical_infos");

            migrationBuilder.AddColumn<Guid>(
                name: "clinic_id",
                table: "patient_medical_infos",
                type: "uuid",
                nullable: true);

            // Rows written before the split belong to the clinic that was last writing for the patient: the one of
            // their latest appointment. A row with no appointment at all keeps no clinic, which means no clinic reads
            // it; the patient still sees it as their own.
            migrationBuilder.Sql(
                """
                UPDATE patient_medical_infos m
                SET clinic_id = (
                    SELECT s.clinic_id
                    FROM appointments a
                    JOIN slots s ON s.id = a.slot_id
                    WHERE a.patient_user_id = m.patient_user_id
                    ORDER BY s.starts_at DESC
                    LIMIT 1
                )
                WHERE m.clinic_id IS NULL;
                """);

            migrationBuilder.CreateIndex(
                name: "ix_patient_medical_infos_clinic_id",
                table: "patient_medical_infos",
                column: "clinic_id");

            migrationBuilder.CreateIndex(
                name: "ux_medical_info_member",
                table: "patient_medical_infos",
                columns: new[] { "patient_user_id", "family_member_id", "clinic_id" },
                unique: true,
                filter: "family_member_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_medical_info_self",
                table: "patient_medical_infos",
                columns: new[] { "patient_user_id", "clinic_id" },
                unique: true,
                filter: "family_member_id IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_patient_medical_infos_clinic_id",
                table: "patient_medical_infos");

            migrationBuilder.DropIndex(
                name: "ux_medical_info_member",
                table: "patient_medical_infos");

            migrationBuilder.DropIndex(
                name: "ux_medical_info_self",
                table: "patient_medical_infos");

            migrationBuilder.DropColumn(
                name: "clinic_id",
                table: "patient_medical_infos");

            migrationBuilder.CreateIndex(
                name: "ux_medical_info_member",
                table: "patient_medical_infos",
                columns: new[] { "patient_user_id", "family_member_id" },
                unique: true,
                filter: "family_member_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_medical_info_self",
                table: "patient_medical_infos",
                column: "patient_user_id",
                unique: true,
                filter: "family_member_id IS NULL");
        }
    }
}
