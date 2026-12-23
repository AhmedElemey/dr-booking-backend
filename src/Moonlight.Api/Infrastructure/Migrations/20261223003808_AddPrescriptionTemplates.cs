using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <summary>
    /// A doctor's own prescription templates (Ahmed, Dec 22, 2026): a named list of drug lines per (clinic, doctor),
    /// so the doctor saves the drugs and doses he repeats and adds them to a prescription in one tap. Nothing here
    /// holds a patient or a visit: a template is a wording, never a record of care.
    /// </summary>
    public partial class AddPrescriptionTemplates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "prescription_templates",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    clinic_id = table.Column<Guid>(type: "uuid", nullable: false),
                    doctor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_prescription_templates", x => x.id);
                    table.ForeignKey(
                        name: "fk_prescription_templates_clinics_clinic_id",
                        column: x => x.clinic_id,
                        principalTable: "clinics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_prescription_templates_doctors_doctor_id",
                        column: x => x.doctor_id,
                        principalTable: "doctors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_prescription_templates_users_created_by",
                        column: x => x.created_by,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "prescription_template_items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    template_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    drug = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    dose = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    frequency = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    duration = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    instructions = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_prescription_template_items", x => x.id);
                    table.ForeignKey(
                        name: "fk_prescription_template_items_prescription_templates_template",
                        column: x => x.template_id,
                        principalTable: "prescription_templates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_prescription_template_items_template_id_sort_order",
                table: "prescription_template_items",
                columns: new[] { "template_id", "sort_order" });

            migrationBuilder.CreateIndex(
                name: "ix_prescription_templates_created_by",
                table: "prescription_templates",
                column: "created_by");

            migrationBuilder.CreateIndex(
                name: "ix_prescription_templates_doctor_id",
                table: "prescription_templates",
                column: "doctor_id");

            migrationBuilder.CreateIndex(
                name: "ux_prescription_templates_clinic_doctor_name",
                table: "prescription_templates",
                columns: new[] { "clinic_id", "doctor_id", "name" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "prescription_template_items");

            migrationBuilder.DropTable(
                name: "prescription_templates");
        }
    }
}
