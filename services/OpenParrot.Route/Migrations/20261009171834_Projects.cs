using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Route.Migrations
{
    /// <inheritdoc />
    public partial class Projects : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProjectParentRunId",
                table: "RouteQueueItems",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProjectParentRunId",
                table: "DeadLetterItems",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProjectRetrievalBudgets",
                columns: table => new
                {
                    BudgetId = table.Column<string>(type: "text", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    Characters = table.Column<int>(type: "integer", nullable: false),
                    SeenJson = table.Column<string>(type: "text", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectRetrievalBudgets", x => x.BudgetId);
                });

            migrationBuilder.CreateTable(
                name: "ProjectRuns",
                columns: table => new
                {
                    RunId = table.Column<string>(type: "text", nullable: false),
                    BudgetId = table.Column<string>(type: "text", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    ChatSessionId = table.Column<string>(type: "text", nullable: false),
                    ProjectId = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectRuns", x => x.RunId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProjectRetrievalBudgets_UserId",
                table: "ProjectRetrievalBudgets",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_ProjectRuns_UserId",
                table: "ProjectRuns",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProjectRetrievalBudgets");

            migrationBuilder.DropTable(
                name: "ProjectRuns");

            migrationBuilder.DropColumn(
                name: "ProjectParentRunId",
                table: "RouteQueueItems");

            migrationBuilder.DropColumn(
                name: "ProjectParentRunId",
                table: "DeadLetterItems");
        }
    }
}
