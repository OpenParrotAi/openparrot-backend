using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Route.Migrations
{
    /// <inheritdoc />
    public partial class DurableRouteClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ClaimedAt",
                table: "RouteQueueItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ExecutionCompleted",
                table: "RouteQueueItems",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ProcessGeneration",
                table: "RouteQueueItems",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RunId",
                table: "RouteQueueItems",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ClaimedQueueItemId",
                table: "DeadLetterItems",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_RouteQueueItems_ProcessGeneration_Id",
                table: "RouteQueueItems",
                columns: new[] { "ProcessGeneration", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_DeadLetterItems_ClaimedQueueItemId",
                table: "DeadLetterItems",
                column: "ClaimedQueueItemId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RouteQueueItems_ProcessGeneration_Id",
                table: "RouteQueueItems");

            migrationBuilder.DropIndex(
                name: "IX_DeadLetterItems_ClaimedQueueItemId",
                table: "DeadLetterItems");

            migrationBuilder.DropColumn(
                name: "ClaimedAt",
                table: "RouteQueueItems");

            migrationBuilder.DropColumn(
                name: "ExecutionCompleted",
                table: "RouteQueueItems");

            migrationBuilder.DropColumn(
                name: "ProcessGeneration",
                table: "RouteQueueItems");

            migrationBuilder.DropColumn(
                name: "RunId",
                table: "RouteQueueItems");

            migrationBuilder.DropColumn(
                name: "ClaimedQueueItemId",
                table: "DeadLetterItems");
        }
    }
}
