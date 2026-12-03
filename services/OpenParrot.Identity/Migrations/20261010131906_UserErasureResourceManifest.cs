using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Identity.Migrations
{
    /// <inheritdoc />
    public partial class UserErasureResourceManifest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "OwnedAgentIds",
                table: "UserErasureJobs",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<string[]>(
                name: "OwnedJobIds",
                table: "UserErasureJobs",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OwnedAgentIds",
                table: "UserErasureJobs");

            migrationBuilder.DropColumn(
                name: "OwnedJobIds",
                table: "UserErasureJobs");
        }
    }
}
