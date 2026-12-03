using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Route.Data;
using OpenParrot.Session.Data;
using OpenParrot.Settings.Data;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class InitialV210MigrationTests(PostgresFixture postgres)
{
    [Fact]
    public async Task FreshInstall_AppliesCompleteMigrationChainPerStateOwningService()
    {
        await AssertFreshInitialAsync(
            new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
                .UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("identity-v210-initial")).Options));
        await AssertFreshInitialAsync(
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>()
                .UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("settings-v210-initial")).Options));
        await AssertFreshInitialAsync(
            new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>()
                .UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("session-v210-initial")).Options));
        await AssertFreshInitialAsync(
            new RouteDbContext(new DbContextOptionsBuilder<RouteDbContext>()
                .UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("route-v210-initial")).Options));
    }

    private static async Task AssertFreshInitialAsync(DbContext context)
    {
        await using (context)
        {
            var migrations = context.Database.GetMigrations().ToArray();
            Assert.NotEmpty(migrations);
            Assert.EndsWith("_InitialV210", migrations[0], StringComparison.Ordinal);
            await context.Database.MigrateAsync();
            Assert.Equal(migrations, (await context.Database.GetAppliedMigrationsAsync()).ToArray());
        }
    }
}
