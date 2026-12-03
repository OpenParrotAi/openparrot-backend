using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenParrot.Settings.Migrations
{
    /// <inheritdoc />
    public partial class ProviderCurrency : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "MonthlyCapUsd",
                table: "ProviderSettings",
                newName: "MonthlyMoneyCap");

            migrationBuilder.AddColumn<string>(
                name: "CurrencyCode",
                table: "ProviderSettings",
                type: "text",
                nullable: false,
                defaultValue: "USD");

            migrationBuilder.AddColumn<string>(
                name: "ImportedPricingJson",
                table: "ProviderSettings",
                type: "text",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.CreateTable(
                name: "BillingCurrency",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CurrencyCode = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Locked = table.Column<bool>(type: "boolean", nullable: false),
                    SelectionInitialized = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingCurrency", x => x.Id);
                });

            migrationBuilder.InsertData(
                table: "BillingCurrency",
                columns: new[] { "Id", "CurrencyCode", "Locked", "SelectionInitialized" },
                values: new object[] { 1, "USD", true, false });

            // Upgrades always lock USD. Only an initially empty schema qualifies
            // for setup, determined under the startup lock before migration.
            migrationBuilder.Sql("""
                UPDATE "ProviderSettings" SET "ModelPricingJson" =
                    replace(replace("ModelPricingJson", 'inputUsdPerMillionTokens', 'inputPricePerMillionTokens'),
                        'outputUsdPerMillionTokens', 'outputPricePerMillionTokens');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "BillingCurrency" WHERE "CurrencyCode" <> 'USD') THEN
                        RAISE EXCEPTION 'Cannot downgrade non-USD monetary data to the USD-only schema';
                    END IF;
                END $$;
                UPDATE "ProviderSettings" SET "ModelPricingJson" =
                    replace(replace("ModelPricingJson", 'inputPricePerMillionTokens', 'inputUsdPerMillionTokens'),
                        'outputPricePerMillionTokens', 'outputUsdPerMillionTokens');
                """);
            migrationBuilder.DropTable(
                name: "BillingCurrency");

            migrationBuilder.DropColumn(
                name: "CurrencyCode",
                table: "ProviderSettings");

            migrationBuilder.DropColumn(
                name: "ImportedPricingJson",
                table: "ProviderSettings");

            migrationBuilder.RenameColumn(
                name: "MonthlyMoneyCap",
                table: "ProviderSettings",
                newName: "MonthlyCapUsd");
        }
    }
}
