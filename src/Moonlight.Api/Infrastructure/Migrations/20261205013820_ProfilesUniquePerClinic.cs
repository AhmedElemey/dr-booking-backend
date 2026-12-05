using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ProfilesUniquePerClinic : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_doctors_user_id",
                table: "doctors");

            migrationBuilder.DropIndex(
                name: "ix_clinic_staff_user_id",
                table: "clinic_staff");

            migrationBuilder.CreateIndex(
                name: "ix_doctors_user_id_clinic_id",
                table: "doctors",
                columns: new[] { "user_id", "clinic_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_clinic_staff_user_id_clinic_id",
                table: "clinic_staff",
                columns: new[] { "user_id", "clinic_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_doctors_user_id_clinic_id",
                table: "doctors");

            migrationBuilder.DropIndex(
                name: "ix_clinic_staff_user_id_clinic_id",
                table: "clinic_staff");

            migrationBuilder.CreateIndex(
                name: "ix_doctors_user_id",
                table: "doctors",
                column: "user_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_clinic_staff_user_id",
                table: "clinic_staff",
                column: "user_id",
                unique: true);
        }
    }
}
