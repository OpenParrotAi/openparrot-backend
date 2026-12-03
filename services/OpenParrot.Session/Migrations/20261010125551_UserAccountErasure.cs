using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Session.Migrations
{
    /// <inheritdoc />
    public partial class UserAccountErasure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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
        }
    }
}
