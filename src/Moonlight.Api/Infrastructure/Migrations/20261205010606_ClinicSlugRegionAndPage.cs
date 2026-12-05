using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ClinicSlugRegionAndPage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "cover_image_url",
                table: "clinics",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "logo_url",
                table: "clinics",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            // Nullable first, so the backfill can run: a slug from the English name, and the governorate the clinic's
            // city sits in. The ALTER at the end turns both NOT NULL, so a clinic that cannot get one stops the migration.
            migrationBuilder.AddColumn<string>(
                name: "region",
                table: "clinics",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "slug",
                table: "clinics",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            // "Smile Care Clinic" -> "smile-care-clinic"; the second clinic that lands on the same slug gets "-2", "-3".
            migrationBuilder.Sql("""
                WITH base AS (
                    SELECT id, created_at, COALESCE(NULLIF(trim(both '-' FROM regexp_replace(lower(name_en), '[^a-z0-9]+', '-', 'g')), ''), 'clinic') AS base_slug
                    FROM clinics
                ), numbered AS (
                    SELECT id, base_slug, row_number() OVER (PARTITION BY base_slug ORDER BY created_at, id) AS n
                    FROM base
                )
                UPDATE clinics c
                SET slug = CASE WHEN d.n = 1 THEN d.base_slug ELSE d.base_slug || '-' || d.n END
                FROM numbered d
                WHERE d.id = c.id;
                """);

            // Mansoura is in Dakahlia, Tanta in Gharbia, Hurghada in the Red Sea, Sharm El Sheikh in South Sinai; every
            // other city is its own governorate.
            migrationBuilder.Sql("""
                UPDATE clinics
                SET region = CASE city
                    WHEN 'Mansoura' THEN 'Dakahlia'
                    WHEN 'Tanta' THEN 'Gharbia'
                    WHEN 'Hurghada' THEN 'Red Sea'
                    WHEN 'Sharm El Sheikh' THEN 'South Sinai'
                    ELSE city
                END
                WHERE region IS NULL;
                """);

            migrationBuilder.AlterColumn<string>(
                name: "region",
                table: "clinics",
                type: "character varying(60)",
                maxLength: 60,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(60)",
                oldMaxLength: 60,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "slug",
                table: "clinics",
                type: "character varying(60)",
                maxLength: 60,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(60)",
                oldMaxLength: 60,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_clinics_region",
                table: "clinics",
                column: "region");

            migrationBuilder.CreateIndex(
                name: "ix_clinics_slug",
                table: "clinics",
                column: "slug",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_clinics_region",
                table: "clinics");

            migrationBuilder.DropIndex(
                name: "ix_clinics_slug",
                table: "clinics");

            migrationBuilder.DropColumn(
                name: "cover_image_url",
                table: "clinics");

            migrationBuilder.DropColumn(
                name: "logo_url",
                table: "clinics");

            migrationBuilder.DropColumn(
                name: "region",
                table: "clinics");

            migrationBuilder.DropColumn(
                name: "slug",
                table: "clinics");
        }
    }
}
