using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddClinicIdToClinicOwnedRows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Nullable first: the backfill below fills every row from the row it already hangs off, and the ALTER at the end
            // turns the column NOT NULL. A row that cannot be traced to a clinic stops the migration instead of landing in
            // the empty guid, so the database never holds a clinic-owned row without its clinic.
            migrationBuilder.AddColumn<Guid>(
                name: "clinic_id",
                table: "waiting_list_entries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "clinic_id",
                table: "services",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "clinic_id",
                table: "reviews",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "clinic_id",
                table: "payments",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "clinic_id",
                table: "appointments",
                type: "uuid",
                nullable: true);

            // An appointment takes its slot's clinic, a payment and a review their appointment's, and a service and a
            // waiting-list entry their doctor's.
            migrationBuilder.Sql("UPDATE appointments a SET clinic_id = s.clinic_id FROM slots s WHERE s.id = a.slot_id;");
            migrationBuilder.Sql("UPDATE payments p SET clinic_id = a.clinic_id FROM appointments a WHERE a.id = p.appointment_id;");
            migrationBuilder.Sql("UPDATE reviews r SET clinic_id = a.clinic_id FROM appointments a WHERE a.id = r.appointment_id;");
            migrationBuilder.Sql("UPDATE services s SET clinic_id = d.clinic_id FROM doctors d WHERE d.id = s.doctor_id;");
            migrationBuilder.Sql("UPDATE waiting_list_entries w SET clinic_id = d.clinic_id FROM doctors d WHERE d.id = w.doctor_id;");

            migrationBuilder.AlterColumn<Guid>(
                name: "clinic_id",
                table: "waiting_list_entries",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "clinic_id",
                table: "services",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "clinic_id",
                table: "reviews",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "clinic_id",
                table: "payments",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "clinic_id",
                table: "appointments",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_waiting_list_entries_clinic_id",
                table: "waiting_list_entries",
                column: "clinic_id");

            migrationBuilder.CreateIndex(
                name: "ix_services_clinic_id",
                table: "services",
                column: "clinic_id");

            migrationBuilder.CreateIndex(
                name: "ix_reviews_clinic_id",
                table: "reviews",
                column: "clinic_id");

            migrationBuilder.CreateIndex(
                name: "ix_payments_clinic_id",
                table: "payments",
                column: "clinic_id");

            migrationBuilder.CreateIndex(
                name: "ix_appointments_clinic_id_created_at",
                table: "appointments",
                columns: new[] { "clinic_id", "created_at" });

            migrationBuilder.AddForeignKey(
                name: "fk_appointments_clinics_clinic_id",
                table: "appointments",
                column: "clinic_id",
                principalTable: "clinics",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_payments_clinics_clinic_id",
                table: "payments",
                column: "clinic_id",
                principalTable: "clinics",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_reviews_clinics_clinic_id",
                table: "reviews",
                column: "clinic_id",
                principalTable: "clinics",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_services_clinics_clinic_id",
                table: "services",
                column: "clinic_id",
                principalTable: "clinics",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_waiting_list_entries_clinics_clinic_id",
                table: "waiting_list_entries",
                column: "clinic_id",
                principalTable: "clinics",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_appointments_clinics_clinic_id",
                table: "appointments");

            migrationBuilder.DropForeignKey(
                name: "fk_payments_clinics_clinic_id",
                table: "payments");

            migrationBuilder.DropForeignKey(
                name: "fk_reviews_clinics_clinic_id",
                table: "reviews");

            migrationBuilder.DropForeignKey(
                name: "fk_services_clinics_clinic_id",
                table: "services");

            migrationBuilder.DropForeignKey(
                name: "fk_waiting_list_entries_clinics_clinic_id",
                table: "waiting_list_entries");

            migrationBuilder.DropIndex(
                name: "ix_waiting_list_entries_clinic_id",
                table: "waiting_list_entries");

            migrationBuilder.DropIndex(
                name: "ix_services_clinic_id",
                table: "services");

            migrationBuilder.DropIndex(
                name: "ix_reviews_clinic_id",
                table: "reviews");

            migrationBuilder.DropIndex(
                name: "ix_payments_clinic_id",
                table: "payments");

            migrationBuilder.DropIndex(
                name: "ix_appointments_clinic_id_created_at",
                table: "appointments");

            migrationBuilder.DropColumn(
                name: "clinic_id",
                table: "waiting_list_entries");

            migrationBuilder.DropColumn(
                name: "clinic_id",
                table: "services");

            migrationBuilder.DropColumn(
                name: "clinic_id",
                table: "reviews");

            migrationBuilder.DropColumn(
                name: "clinic_id",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "clinic_id",
                table: "appointments");
        }
    }
}
