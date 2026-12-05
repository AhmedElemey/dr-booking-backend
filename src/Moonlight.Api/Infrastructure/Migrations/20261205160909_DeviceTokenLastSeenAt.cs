using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moonlight.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DeviceTokenLastSeenAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "last_seen_at",
                table: "device_tokens",
                type: "timestamp with time zone",
                nullable: true);

            // Nothing recorded a later sign of life before this column existed, so the last time a registered device was
            // seen is the moment it registered. Starting every row at the same instant would make the cap drop an
            // arbitrary device instead of the one that had been silent longest.
            migrationBuilder.Sql("UPDATE device_tokens SET last_seen_at = created_at WHERE last_seen_at IS NULL;");

            migrationBuilder.AlterColumn<DateTime>(
                name: "last_seen_at",
                table: "device_tokens",
                type: "timestamp with time zone",
                nullable: false,
                oldClrType: typeof(DateTime),
                oldType: "timestamp with time zone",
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "last_seen_at",
                table: "device_tokens");
        }
    }
}
