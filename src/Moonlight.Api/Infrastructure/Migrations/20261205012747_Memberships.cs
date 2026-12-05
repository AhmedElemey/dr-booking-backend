using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Memberships : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "memberships",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    clinic_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    is_clinic_admin = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_memberships", x => x.id);
                    table.ForeignKey(
                        name: "fk_memberships_clinics_clinic_id",
                        column: x => x.clinic_id,
                        principalTable: "clinics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_memberships_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_memberships_clinic_id",
                table: "memberships",
                column: "clinic_id");

            migrationBuilder.CreateIndex(
                name: "ix_memberships_user_id_clinic_id",
                table: "memberships",
                columns: new[] { "user_id", "clinic_id" },
                unique: true);

            // Every doctor and every staff member already belongs to a clinic: the memberships start as exactly that, so
            // a login answers the same clinic it answered before this table existed.
            migrationBuilder.Sql("""
                INSERT INTO memberships (id, user_id, clinic_id, role, is_clinic_admin, created_at)
                SELECT gen_random_uuid(), d.user_id, d.clinic_id, 'Doctor', false, d.created_at
                FROM doctors d
                WHERE NOT EXISTS (SELECT 1 FROM memberships m WHERE m.user_id = d.user_id AND m.clinic_id = d.clinic_id);

                INSERT INTO memberships (id, user_id, clinic_id, role, is_clinic_admin, created_at)
                SELECT gen_random_uuid(), s.user_id, s.clinic_id, 'ClinicStaff', s.is_admin, now()
                FROM clinic_staff s
                WHERE NOT EXISTS (SELECT 1 FROM memberships m WHERE m.user_id = s.user_id AND m.clinic_id = s.clinic_id);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "memberships");
        }
    }
}
