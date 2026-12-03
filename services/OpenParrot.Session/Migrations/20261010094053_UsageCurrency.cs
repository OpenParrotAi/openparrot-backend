using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenParrot.Session.Migrations
{
    /// <inheritdoc />
    public partial class UsageCurrency : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "DollarLimitUsd",
                table: "UserUsageLimits",
                newName: "MoneyLimit");

            migrationBuilder.RenameColumn(
                name: "EstimatedCostUsd",
                table: "UsageRecords",
                newName: "EstimatedCost");

            migrationBuilder.AddColumn<string>(
                name: "CurrencyCode",
                table: "UserUsageLimits",
                type: "text",
                nullable: false,
                defaultValue: "USD");

            migrationBuilder.AddColumn<string>(
                name: "CurrencyCode",
                table: "UsageRecords",
                type: "text",
                nullable: false,
                defaultValue: "USD");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "UsageRecords" WHERE "CurrencyCode" <> 'USD')
                        OR EXISTS (SELECT 1 FROM "UserUsageLimits" WHERE "CurrencyCode" <> 'USD') THEN
                        RAISE EXCEPTION 'Cannot downgrade non-USD monetary data to the USD-only schema';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropColumn(
                name: "CurrencyCode",
                table: "UserUsageLimits");

            migrationBuilder.DropColumn(
                name: "CurrencyCode",
                table: "UsageRecords");

            migrationBuilder.RenameColumn(
                name: "MoneyLimit",
                table: "UserUsageLimits",
                newName: "DollarLimitUsd");

            migrationBuilder.RenameColumn(
                name: "EstimatedCost",
                table: "UsageRecords",
                newName: "EstimatedCostUsd");
        }
    }
}
