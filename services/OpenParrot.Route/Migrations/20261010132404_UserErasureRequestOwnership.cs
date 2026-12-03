using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Route.Migrations
{
    /// <inheritdoc />
    public partial class UserErasureRequestOwnership : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "UserId",
                table: "RouteIdempotencyRecords",
                type: "text",
                nullable: true);
            migrationBuilder.Sql("""
                UPDATE "RouteIdempotencyRecords" AS r SET "UserId" = q."UserId"
                FROM "RouteQueueItems" AS q WHERE r."RequestId" = q."Id"::text;
                UPDATE "RouteIdempotencyRecords" AS r SET "UserId" = d."UserId"
                FROM "DeadLetterItems" AS d
                WHERE r."UserId" IS NULL AND r."RequestId" = d."ClaimedQueueItemId"::text;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UserId",
                table: "RouteIdempotencyRecords");
        }
    }
}
