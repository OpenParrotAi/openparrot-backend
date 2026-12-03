using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Identity.Migrations
{
    /// <inheritdoc />
    public partial class UserAccountErasure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "AttachmentStorageKeys",
                table: "UserErasureJobs",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<bool>(
                name: "AttachmentsCollected",
                table: "UserErasureJobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AutomaticStartAt",
                table: "UserErasureJobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "StartedAt",
                table: "UserErasureJobs",
                type: "timestamp with time zone",
                nullable: true);

            // Legacy jobs already used RequestedAt as their SLA origin. Do not
            // postpone them or reset their established completion deadline.
            migrationBuilder.Sql("""
                UPDATE "UserErasureJobs" SET "StartedAt" = "RequestedAt"
                WHERE "AttemptCount" > 0;
                """);

            migrationBuilder.CreateTable(
                name: "UserErasureTombstones",
                columns: table => new
                {
                    UserIdHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ErasedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserErasureTombstones", x => x.UserIdHash);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UserErasureTombstones");

            migrationBuilder.DropColumn(
                name: "AttachmentStorageKeys",
                table: "UserErasureJobs");

            migrationBuilder.DropColumn(
                name: "AttachmentsCollected",
                table: "UserErasureJobs");

            migrationBuilder.DropColumn(
                name: "AutomaticStartAt",
                table: "UserErasureJobs");

            migrationBuilder.DropColumn(
                name: "StartedAt",
                table: "UserErasureJobs");
        }
    }
}
