using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenParrot.Settings.Data;
using OpenParrot.Session.Data;
using OpenParrot.Settings.Services;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class CurrencyMigrationTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingSchema_AlwaysMigratesToLockedUsd_AndPreservesPrices(bool withProvider)
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("currency-upgrade");
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(connection).Options);
        await db.GetService<IMigrator>().MigrateAsync("20261002175123_McpToolDiscovery");
        if (withProvider)
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "ProviderSettings" ("Provider", "AvailableModelsJson", "EnabledModelsJson", "ModelPricingJson", "MonthlyCapUsd", "UpdatedAt")
                VALUES ('OpenAI', '["gpt-4o"]', '["gpt-4o"]', '[{{"model":"gpt-4o","inputUsdPerMillionTokens":2.123456,"outputUsdPerMillionTokens":8.654321}}]', 12.345678, NOW());
                """);
        await SettingsDatabaseInitialization.MigrateAsync(db, default);
        var currency = await db.BillingCurrencies.SingleAsync();
        Assert.Equal("USD", currency.CurrencyCode);
        Assert.True(currency.Locked);
        if (withProvider)
        {
            var provider = await db.ProviderSettings.SingleAsync();
            Assert.Equal(12.345678m, provider.MonthlyMoneyCap);
            Assert.Contains("\"inputPricePerMillionTokens\":2.123456", provider.ModelPricingJson);
            Assert.Contains("\"outputPricePerMillionTokens\":8.654321", provider.ModelPricingJson);
            Assert.Equal("USD", provider.CurrencyCode);
        }
    }

    [Fact]
    public async Task ExistingUsageAndMoneyLimits_MigrateToUsd_WithoutChangingAmounts()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("currency-session-upgrade");
        await using var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options);
        await db.GetService<IMigrator>().MigrateAsync("20261010080445_ChatSessionUsage");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "UsageRecords" ("UsageId", "RunId", "AgentId", "UserId", "Channel", "Provider", "Model", "EstimatedCostUsd", "OccurredAt")
            VALUES ('usage-1', 'run', 'agent', 'user', 0, 'OpenAI', 'gpt-4o', 0.123456, NOW()),
                   ('usage-2', 'run', 'agent', 'user', 0, 'OpenAI', 'gpt-4o', 0.654321, NOW()),
                   ('usage-3', 'run', 'agent', 'user', 0, 'OpenAI', 'gpt-4o', NULL, NOW());
            INSERT INTO "UserUsageLimits" ("UserId", "Kind", "DollarLimitUsd", "UpdatedAt")
            VALUES ('user', 2, 12.345678, NOW());
            """);
        await db.Database.MigrateAsync();
        var records = await db.UsageRecords.OrderBy(row => row.UsageId).ToListAsync();
        Assert.All(records, row => Assert.Equal("USD", row.CurrencyCode));
        Assert.Equal(0.777777m, records.Sum(row => row.EstimatedCost));
        Assert.Null(records[2].EstimatedCost);
        var limit = await db.UserUsageLimits.SingleAsync();
        Assert.Equal("USD", limit.CurrencyCode);
        Assert.Equal(12.345678m, limit.MoneyLimit);
    }

    [Fact]
    public async Task EmptySchema_AllowsSetup_AndRestartNeverUnlocksIt()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("currency-new");
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(connection).Options);
        await SettingsDatabaseInitialization.MigrateAsync(db, default);
        Assert.False((await db.BillingCurrencies.AsNoTracking().SingleAsync()).Locked);
        await db.BillingCurrencies.ExecuteUpdateAsync(set => set.SetProperty(row => row.Locked, true).SetProperty(row => row.CurrencyCode, "EUR"));
        await SettingsDatabaseInitialization.MigrateAsync(db, default);
        var after = await db.BillingCurrencies.AsNoTracking().SingleAsync();
        Assert.True(after.Locked);
        Assert.Equal("EUR", after.CurrencyCode);
    }
}
