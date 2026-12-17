using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <summary>
    /// The specialty list has a fixed order now: the ten general branches first in the order Ahmed named, then the six
    /// dental ones, instead of alphabetical by the localized name (which put a dental branch first on a platform for
    /// every specialty). The column is added with a default of 0 and every existing row is then given its number, so
    /// nothing has to be renumbered later: a new specialty takes the next free number.
    /// </summary>
    public partial class AddSpecialtySortOrder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "sort_order",
                table: "specialties",
                type: "integer",
                nullable: false,
                defaultValue: 0);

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
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000101"),
                column: "sort_order",
                value: 10);
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000102"),
                column: "sort_order",
                value: 11);
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000104"),
                column: "sort_order",
                value: 12);
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000103"),
                column: "sort_order",
                value: 13);
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000105"),
                column: "sort_order",
                value: 14);
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000106"),
                column: "sort_order",
                value: 15);
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000107"),
                column: "sort_order",
                value: 16);
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000108"),
                column: "sort_order",
                value: 17);
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000109"),
                column: "sort_order",
                value: 18);
            migrationBuilder.UpdateData(
                table: "specialties",
                keyColumn: "id",
                keyValue: new Guid("a1000000-0000-0000-0000-000000000110"),
                column: "sort_order",
                value: 19);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "sort_order",
                table: "specialties");
        }
    }
}
