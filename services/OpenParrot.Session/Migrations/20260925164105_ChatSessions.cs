using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenParrot.Session.Migrations
{
    /// <inheritdoc />
    public partial class ChatSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SessionMessages_AgentId_UserId_Channel_Timestamp",
                table: "SessionMessages");

            migrationBuilder.DropIndex(
                name: "IX_SessionHistoryMetrics_AgentId_UserId_Channel",
                table: "SessionHistoryMetrics");

            migrationBuilder.DropIndex(
                name: "IX_SessionContextCheckpoints_AgentId_UserId_Channel",
                table: "SessionContextCheckpoints");

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "SessionMessages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "SessionHistoryMetrics",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "SessionHistoryCompressionOperations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "SessionContextCheckpoints",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "Runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChatSessionId",
                table: "PendingQuestions",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ChatSessions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ChatSessionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Channel = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                    TitleIsManual = table.Column<bool>(type: "boolean", nullable: false),
                    TitleGenerated = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastActivityAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatSessions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SessionMessages_AgentId_UserId_Channel_ChatSessionId_Timest~",
                table: "SessionMessages",
                columns: new[] { "AgentId", "UserId", "Channel", "ChatSessionId", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_SessionMessages_ChatSessionId",
                table: "SessionMessages",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_SessionHistoryMetrics_AgentId_UserId_Channel_ChatSessionId",
                table: "SessionHistoryMetrics",
                columns: new[] { "AgentId", "UserId", "Channel", "ChatSessionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SessionHistoryMetrics_ChatSessionId",
                table: "SessionHistoryMetrics",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_SessionHistoryCompressionOperations_ChatSessionId",
                table: "SessionHistoryCompressionOperations",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_SessionContextCheckpoints_AgentId_UserId_Channel_ChatSessio~",
                table: "SessionContextCheckpoints",
                columns: new[] { "AgentId", "UserId", "Channel", "ChatSessionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SessionContextCheckpoints_ChatSessionId",
                table: "SessionContextCheckpoints",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_Runs_ChatSessionId",
                table: "Runs",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_PendingQuestions_ChatSessionId",
                table: "PendingQuestions",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_ChatSessions_AgentId_UserId_Channel",
                table: "ChatSessions",
                columns: new[] { "AgentId", "UserId", "Channel" },
                unique: true,
                filter: "\"IsDefault\" = TRUE");

            migrationBuilder.CreateIndex(
                name: "IX_ChatSessions_ChatSessionId",
                table: "ChatSessions",
                column: "ChatSessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChatSessions_UserId_AgentId_Channel_LastActivityAt_Id",
                table: "ChatSessions",
                columns: new[] { "UserId", "AgentId", "Channel", "LastActivityAt", "Id" });
            migrationBuilder.Sql("""
                INSERT INTO "ChatSessions" ("ChatSessionId", "AgentId", "UserId", "Channel", "Title", "IsDefault", "TitleIsManual", "TitleGenerated", "CreatedAt", "LastActivityAt")
                SELECT replace(gen_random_uuid()::text, '-', ''), "AgentId", "UserId", "Channel", 'Previous chat', true, false, true, min("At"), max("At")
                FROM (
                SELECT "AgentId", "UserId", "Channel", "Timestamp" AS "At" FROM "SessionMessages"
                UNION ALL
                SELECT "AgentId", "UserId", "Channel", "ObservedAt" AS "At" FROM "SessionHistoryMetrics"
                UNION ALL
                SELECT "AgentId", "UserId", "Channel", "UpdatedAt" AS "At" FROM "SessionContextCheckpoints"
                UNION ALL
                SELECT "AgentId", "UserId", "Channel", "RequestedAt" AS "At" FROM "SessionHistoryCompressionOperations"
                UNION ALL
                SELECT "AgentId", "UserId", "Channel", "CreatedAt" AS "At" FROM "Runs"
                UNION ALL
                SELECT "AgentId", "UserId", "Channel", "CreatedAt" AS "At" FROM "PendingQuestions"
                UNION ALL
                SELECT COALESCE("OwnerAgentId", "AgentId"), "UserId", "Channel", "CreatedAt" AS "At" FROM "PendingQuestions"
                ) AS scopes GROUP BY "AgentId", "UserId", "Channel";
                UPDATE "SessionMessages" AS record SET "ChatSessionId" = chat."ChatSessionId" FROM "ChatSessions" AS chat WHERE record."AgentId" = chat."AgentId" AND record."UserId" = chat."UserId" AND record."Channel" = chat."Channel";
                UPDATE "SessionHistoryMetrics" AS record SET "ChatSessionId" = chat."ChatSessionId" FROM "ChatSessions" AS chat WHERE record."AgentId" = chat."AgentId" AND record."UserId" = chat."UserId" AND record."Channel" = chat."Channel";
                UPDATE "SessionContextCheckpoints" AS record SET "ChatSessionId" = chat."ChatSessionId" FROM "ChatSessions" AS chat WHERE record."AgentId" = chat."AgentId" AND record."UserId" = chat."UserId" AND record."Channel" = chat."Channel";
                UPDATE "SessionHistoryCompressionOperations" AS record SET "ChatSessionId" = chat."ChatSessionId" FROM "ChatSessions" AS chat WHERE record."AgentId" = chat."AgentId" AND record."UserId" = chat."UserId" AND record."Channel" = chat."Channel";
                UPDATE "Runs" AS record SET "ChatSessionId" = chat."ChatSessionId" FROM "ChatSessions" AS chat WHERE record."AgentId" = chat."AgentId" AND record."UserId" = chat."UserId" AND record."Channel" = chat."Channel";
                UPDATE "PendingQuestions" AS record SET "ChatSessionId" = chat."ChatSessionId" FROM "ChatSessions" AS chat WHERE COALESCE(record."OwnerAgentId", record."AgentId") = chat."AgentId" AND record."UserId" = chat."UserId" AND record."Channel" = chat."Channel";
                UPDATE "Runs" AS run SET "ChatSessionId" = question."ChatSessionId"
                FROM "PendingQuestions" AS question
                WHERE run."RunId" = question."RunId" AND run."UserId" = question."UserId" AND run."Channel" = question."Channel";
                UPDATE "SessionMessages" AS message SET "ChatSessionId" = run."ChatSessionId"
                FROM "Runs" AS run
                WHERE message."RunId" = run."RunId" AND message."UserId" = run."UserId" AND message."Channel" = run."Channel";

                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "ChatSessions" WHERE NOT "IsDefault") THEN
                        RAISE EXCEPTION 'Restore the pre-upgrade backup to roll back after creating additional chats.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "ChatSessions");

            migrationBuilder.DropIndex(
                name: "IX_SessionMessages_AgentId_UserId_Channel_ChatSessionId_Timest~",
                table: "SessionMessages");

            migrationBuilder.DropIndex(
                name: "IX_SessionMessages_ChatSessionId",
                table: "SessionMessages");

            migrationBuilder.DropIndex(
                name: "IX_SessionHistoryMetrics_AgentId_UserId_Channel_ChatSessionId",
                table: "SessionHistoryMetrics");

            migrationBuilder.DropIndex(
                name: "IX_SessionHistoryMetrics_ChatSessionId",
                table: "SessionHistoryMetrics");

            migrationBuilder.DropIndex(
                name: "IX_SessionHistoryCompressionOperations_ChatSessionId",
                table: "SessionHistoryCompressionOperations");

            migrationBuilder.DropIndex(
                name: "IX_SessionContextCheckpoints_AgentId_UserId_Channel_ChatSessio~",
                table: "SessionContextCheckpoints");

            migrationBuilder.DropIndex(
                name: "IX_SessionContextCheckpoints_ChatSessionId",
                table: "SessionContextCheckpoints");

            migrationBuilder.DropIndex(
                name: "IX_Runs_ChatSessionId",
                table: "Runs");

            migrationBuilder.DropIndex(
                name: "IX_PendingQuestions_ChatSessionId",
                table: "PendingQuestions");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "SessionMessages");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "SessionHistoryMetrics");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "SessionHistoryCompressionOperations");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "SessionContextCheckpoints");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "PendingQuestions");

            migrationBuilder.CreateIndex(
                name: "IX_SessionMessages_AgentId_UserId_Channel_Timestamp",
                table: "SessionMessages",
                columns: new[] { "AgentId", "UserId", "Channel", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_SessionHistoryMetrics_AgentId_UserId_Channel",
                table: "SessionHistoryMetrics",
                columns: new[] { "AgentId", "UserId", "Channel" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SessionContextCheckpoints_AgentId_UserId_Channel",
                table: "SessionContextCheckpoints",
                columns: new[] { "AgentId", "UserId", "Channel" },
                unique: true);
        }
    }
}
