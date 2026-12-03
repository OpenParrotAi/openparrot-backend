using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Session.Migrations
{
    /// <inheritdoc />
    public partial class ChatSessionUsage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "UsageRecords",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            // Only existing runs with matching resource claims can safely attribute historical usage.
            migrationBuilder.Sql("""
                UPDATE "UsageRecords" AS usage SET "ChatSessionId" = run."ChatSessionId"
                FROM "Runs" AS run
                WHERE usage."RunId" = run."RunId"
                  AND usage."AgentId" = run."AgentId"
                  AND usage."UserId" = run."UserId"
                  AND usage."Channel" = run."Channel"
                  AND run."ChatSessionId" IS NOT NULL;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_UsageRecords_ChatSessionId",
                table: "UsageRecords",
                column: "ChatSessionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UsageRecords_ChatSessionId",
                table: "UsageRecords");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "UsageRecords");
        }
    }
}
