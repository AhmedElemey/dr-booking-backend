using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <summary>
    /// The platform is for every specialty, not only dentistry: ten general branches join the six dental ones that
    /// shipped first. The dental ids do not move because existing doctors point at them. A specialty is still added
    /// the same way it always was: the row goes into ReferenceData, and a migration inserts it.
    /// </summary>
    public partial class AddGeneralSpecialties : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                table: "specialties",
                columns: new[] { "id", "name_ar", "name_en" },
                values: new object[,]
                {
                    { new Guid("a1000000-0000-0000-0000-000000000101"), "الباطنة", "Internal Medicine" },
                    { new Guid("a1000000-0000-0000-0000-000000000102"), "طب الأطفال", "Pediatrics" },
                    { new Guid("a1000000-0000-0000-0000-000000000103"), "الجلدية", "Dermatology" },
                    { new Guid("a1000000-0000-0000-0000-000000000104"), "النساء والتوليد", "Obstetrics and Gynecology" },
                    { new Guid("a1000000-0000-0000-0000-000000000105"), "العظام", "Orthopedics" },
                    { new Guid("a1000000-0000-0000-0000-000000000106"), "الأنف والأذن والحنجرة", "Ear, Nose and Throat" },
                    { new Guid("a1000000-0000-0000-0000-000000000107"), "العيون", "Ophthalmology" },
                    { new Guid("a1000000-0000-0000-0000-000000000108"), "القلب", "Cardiology" },
                    { new Guid("a1000000-0000-0000-0000-000000000109"), "الطب النفسي", "Psychiatry" },
                    { new Guid("a1000000-0000-0000-0000-000000000110"), "المسالك البولية", "Urology" }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000101"));
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000102"));
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000103"));
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000104"));
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000105"));
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000106"));
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000107"));
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000108"));
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000109"));
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000110"));
        }
    }
}
