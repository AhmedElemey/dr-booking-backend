using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMedicalRecordAccesses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "medical_record_accesses",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    clinic_id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    family_member_id = table.Column<Guid>(type: "uuid", nullable: true),
                    resource_id = table.Column<Guid>(type: "uuid", nullable: false),
                    resource = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    action = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_medical_record_accesses", x => x.id);
                    table.ForeignKey(
                        name: "fk_medical_record_accesses_users_actor_user_id",
                        column: x => x.actor_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_medical_record_accesses_actor_user_id",
                table: "medical_record_accesses",
                column: "actor_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_medical_record_accesses_clinic_id_patient_user_id_created_at",
                table: "medical_record_accesses",
                columns: new[] { "clinic_id", "patient_user_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_medical_record_accesses_resource_id",
                table: "medical_record_accesses",
                column: "resource_id");

            // Append-only at the database level, not only in code: no UPDATE and no DELETE, ever.
            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION medical_record_accesses_append_only() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'medical_record_accesses is append-only';
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER medical_record_accesses_append_only
                    BEFORE UPDATE OR DELETE ON medical_record_accesses
                    FOR EACH ROW EXECUTE FUNCTION medical_record_accesses_append_only();

                CREATE TRIGGER medical_record_accesses_no_truncate
                    BEFORE TRUNCATE ON medical_record_accesses
                    FOR EACH STATEMENT EXECUTE FUNCTION medical_record_accesses_append_only();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS medical_record_accesses_append_only ON medical_record_accesses;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS medical_record_accesses_no_truncate ON medical_record_accesses;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS medical_record_accesses_append_only();");

            migrationBuilder.DropTable(
                name: "medical_record_accesses");
        }
    }
}
