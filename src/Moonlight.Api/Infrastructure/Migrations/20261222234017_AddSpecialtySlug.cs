using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSpecialtySlug : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "slug",
                table: "specialties",
                type: "character varying(80)",
                maxLength: 80,
                nullable: false,
                defaultValue: "");

            // A specialty that is not one of the seeded rows still gets a slug: its English name, lowercased with
            // hyphens, and a numeric suffix where two names collapse to the same slug. The seeded rows are updated
            // below with the slug they are known by, so their addresses stay what they are.
            migrationBuilder.Sql("""
                WITH named AS (
                    SELECT id, lower(regexp_replace(trim(name_en), '[^a-zA-Z0-9]+', '-', 'g')) AS base
                    FROM specialties
                    WHERE slug = '' OR slug IS NULL
                ), trimmed AS (
                    SELECT id, trim(both '-' from base) AS base FROM named
                ), numbered AS (
                    SELECT id, base, row_number() OVER (PARTITION BY base ORDER BY id) AS n FROM trimmed
                )
                UPDATE specialties s
                SET slug = CASE WHEN numbered.n = 1 THEN numbered.base ELSE numbered.base || '-' || numbered.n END
                FROM numbered
                WHERE s.id = numbered.id;
                """);

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000001"),
                column: "slug",
                value: "general-dentistry");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000002"),
                column: "slug",
                value: "orthodontics");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000003"),
                column: "slug",
                value: "pediatric-dentistry");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000004"),
                column: "slug",
                value: "endodontics");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000005"),
                column: "slug",
                value: "cosmetic-dentistry");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000006"),
                column: "slug",
                value: "oral-surgery");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000101"),
                column: "slug",
                value: "internal-medicine");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000102"),
                column: "slug",
                value: "pediatrics");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000103"),
                column: "slug",
                value: "dermatology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000104"),
                column: "slug",
                value: "obstetrics-and-gynecology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000105"),
                column: "slug",
                value: "orthopedics");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000106"),
                column: "slug",
                value: "ear-nose-and-throat");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000107"),
                column: "slug",
                value: "ophthalmology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000108"),
                column: "slug",
                value: "cardiology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000109"),
                column: "slug",
                value: "psychiatry");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000110"),
                column: "slug",
                value: "urology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000111"),
                column: "slug",
                value: "physical-therapy");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000112"),
                column: "slug",
                value: "neurology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000113"),
                column: "slug",
                value: "general-surgery");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000114"),
                column: "slug",
                value: "gastroenterology-hepatology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000115"),
                column: "slug",
                value: "chest-pulmonology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000116"),
                column: "slug",
                value: "diabetes-endocrinology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000117"),
                column: "slug",
                value: "nephrology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000118"),
                column: "slug",
                value: "clinical-nutrition");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000119"),
                column: "slug",
                value: "plastic-surgery");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000120"),
                column: "slug",
                value: "andrology-infertility");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000121"),
                column: "slug",
                value: "rheumatology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000122"),
                column: "slug",
                value: "allergy-immunology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000123"),
                column: "slug",
                value: "oncology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000124"),
                column: "slug",
                value: "hematology");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000125"),
                column: "slug",
                value: "neurosurgery");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000126"),
                column: "slug",
                value: "speech-therapy");

            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000127"),
                column: "slug",
                value: "family-medicine");

            migrationBuilder.CreateIndex(
                name: "ix_specialties_slug",
                table: "specialties",
                column: "slug",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_specialties_slug",
                table: "specialties");

            migrationBuilder.DropColumn(
                name: "slug",
                table: "specialties");
        }
    }
}
