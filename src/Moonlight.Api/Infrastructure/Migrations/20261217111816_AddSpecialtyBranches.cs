using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSpecialtyBranches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000001"),
                column: "sort_order",
                value: 100);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000002"),
                column: "sort_order",
                value: 101);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000003"),
                column: "sort_order",
                value: 102);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000004"),
                column: "sort_order",
                value: 103);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000005"),
                column: "sort_order",
                value: 104);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000006"),
                column: "sort_order",
                value: 105);

            migrationBuilder.InsertData(
                table: "specialties",
                columns: new[] { "id", "name_ar", "name_en", "sort_order" },
                values: new object[,]
                {
                    { new Guid("a1000000-0000-0000-0000-000000000111"), "العلاج الطبيعي", "Physical Therapy", 30 },
                    { new Guid("a1000000-0000-0000-0000-000000000112"), "المخ والأعصاب", "Neurology", 31 },
                    { new Guid("a1000000-0000-0000-0000-000000000113"), "الجراحة العامة", "General Surgery", 32 },
                    { new Guid("a1000000-0000-0000-0000-000000000114"), "الجهاز الهضمي والكبد", "Gastroenterology & Hepatology", 33 },
                    { new Guid("a1000000-0000-0000-0000-000000000115"), "الصدر", "Chest & Pulmonology", 34 },
                    { new Guid("a1000000-0000-0000-0000-000000000116"), "السكر والغدد الصماء", "Diabetes & Endocrinology", 35 },
                    { new Guid("a1000000-0000-0000-0000-000000000117"), "الكلى", "Nephrology", 36 },
                    { new Guid("a1000000-0000-0000-0000-000000000118"), "التغذية العلاجية", "Clinical Nutrition", 37 },
                    { new Guid("a1000000-0000-0000-0000-000000000119"), "جراحة التجميل", "Plastic Surgery", 38 },
                    { new Guid("a1000000-0000-0000-0000-000000000120"), "الذكورة والعقم", "Andrology & Infertility", 39 },
                    { new Guid("a1000000-0000-0000-0000-000000000121"), "الروماتيزم", "Rheumatology", 40 },
                    { new Guid("a1000000-0000-0000-0000-000000000122"), "الحساسية والمناعة", "Allergy & Immunology", 41 },
                    { new Guid("a1000000-0000-0000-0000-000000000123"), "الأورام", "Oncology", 42 },
                    { new Guid("a1000000-0000-0000-0000-000000000124"), "أمراض الدم", "Hematology", 43 },
                    { new Guid("a1000000-0000-0000-0000-000000000125"), "جراحة المخ والأعصاب", "Neurosurgery", 44 },
                    { new Guid("a1000000-0000-0000-0000-000000000126"), "التخاطب", "Speech Therapy", 45 },
                    { new Guid("a1000000-0000-0000-0000-000000000127"), "طب الأسرة", "Family Medicine", 46 }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000111"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000112"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000113"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000114"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000115"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000116"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000117"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000118"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000119"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000120"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000121"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000122"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000123"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000124"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000125"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000126"));

            migrationBuilder.DeleteData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000127"));

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000001"),
                column: "sort_order",
                value: 20);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000002"),
                column: "sort_order",
                value: 21);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000003"),
                column: "sort_order",
                value: 22);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000004"),
                column: "sort_order",
                value: 23);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000005"),
                column: "sort_order",
                value: 24);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000006"),
                column: "sort_order",
                value: 25);
        }
    }
}
