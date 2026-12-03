using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Settings.Migrations
{
    /// <inheritdoc />
    public partial class PersonalVaultAgentAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AgentAccessMode",
                table: "UserWorkspaceProfiles",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);
            migrationBuilder.Sql("""
                UPDATE "UserWorkspaceProfiles"
                SET "AgentAccessMode" = "AccessMode"
                WHERE "AgentAccessMode" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AgentAccessMode",
                table: "UserWorkspaceProfiles");
        }
    }
}
