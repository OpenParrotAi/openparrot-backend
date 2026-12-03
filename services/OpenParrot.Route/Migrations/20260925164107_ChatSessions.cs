using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Route.Migrations
{
    /// <inheritdoc />
    public partial class ChatSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RouteScopeGates_AgentId_UserId_Channel",
                table: "RouteScopeGates");

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "StandaloneDelegations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "RouteScopeGates",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "RouteQueueItems",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "DelegationPlans",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ResumeEnqueuedAt",
                table: "DelegationPlans",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "DeadLetterItems",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ChatActivities",
                columns: table => new
                {
                    QueueItemId = table.Column<long>(type: "bigint", nullable: false),
                    ChatSessionId = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatActivities", x => x.QueueItemId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StandaloneDelegations_ChatSessionId",
                table: "StandaloneDelegations",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_RouteScopeGates_AgentId_UserId_Channel_ChatSessionId",
                table: "RouteScopeGates",
                columns: new[] { "AgentId", "UserId", "Channel", "ChatSessionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RouteScopeGates_ChatSessionId",
                table: "RouteScopeGates",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_RouteQueueItems_ChatSessionId",
                table: "RouteQueueItems",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationPlans_ChatSessionId",
                table: "DelegationPlans",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_DeadLetterItems_ChatSessionId",
                table: "DeadLetterItems",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_ChatActivities_ChatSessionId",
                table: "ChatActivities",
                column: "ChatSessionId");
            migrationBuilder.Sql("""
                UPDATE "DelegationPlans" SET "ResumeEnqueuedAt" = "CompletedAt"
                WHERE "ResumeRunId" IS NOT NULL AND "CompletedAt" IS NOT NULL
                  AND "Status" IN ('Completed', 'Failed', 'Cancelled');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChatActivities");

            migrationBuilder.DropIndex(
                name: "IX_StandaloneDelegations_ChatSessionId",
                table: "StandaloneDelegations");

            migrationBuilder.DropIndex(
                name: "IX_RouteScopeGates_AgentId_UserId_Channel_ChatSessionId",
                table: "RouteScopeGates");

            migrationBuilder.DropIndex(
                name: "IX_RouteScopeGates_ChatSessionId",
                table: "RouteScopeGates");

            migrationBuilder.DropIndex(
                name: "IX_RouteQueueItems_ChatSessionId",
                table: "RouteQueueItems");

            migrationBuilder.DropIndex(
                name: "IX_DelegationPlans_ChatSessionId",
                table: "DelegationPlans");

            migrationBuilder.DropIndex(
                name: "IX_DeadLetterItems_ChatSessionId",
                table: "DeadLetterItems");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "StandaloneDelegations");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "RouteScopeGates");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "RouteQueueItems");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "DelegationPlans");

            migrationBuilder.DropColumn(
                name: "ResumeEnqueuedAt",
                table: "DelegationPlans");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "DeadLetterItems");

            migrationBuilder.CreateIndex(
                name: "IX_RouteScopeGates_AgentId_UserId_Channel",
                table: "RouteScopeGates",
                columns: new[] { "AgentId", "UserId", "Channel" },
                unique: true);
        }
    }
}
