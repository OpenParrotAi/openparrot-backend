using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Session.Migrations
{
    /// <inheritdoc />
    public partial class RetainedStatistics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RunStatistics",
                columns: table => new
                {
                    RunId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunStatistics", x => x.RunId);
                });

            migrationBuilder.CreateTable(
                name: "TaskStatistics",
                columns: table => new
                {
                    TaskId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskStatistics", x => x.TaskId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RunStatistics_AgentId",
                table: "RunStatistics",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_RunStatistics_CreatedAt",
                table: "RunStatistics",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_RunStatistics_UserId",
                table: "RunStatistics",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_TaskStatistics_AgentId",
                table: "TaskStatistics",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_TaskStatistics_CreatedAt",
                table: "TaskStatistics",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_TaskStatistics_UserId",
                table: "TaskStatistics",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RunStatistics");

            migrationBuilder.DropTable(
                name: "TaskStatistics");
        }
    }
}
