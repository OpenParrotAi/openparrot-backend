using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class ScheduledJobStateStoreTests(PostgresFixture postgres)
{
    [Fact]
    public async Task UpsertAsync_CreatesAndUpdatesScheduledJobState()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("job-state");
        var options = new DbContextOptionsBuilder<RouteDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        await using var dbContext = new RouteDbContext(options);
        await dbContext.Database.MigrateAsync();
        var store = new ScheduledJobStateStore(dbContext);
        var firstScheduledAt = new DateTimeOffset(2026, 4, 5, 6, 0, 0, TimeSpan.Zero);
        var secondScheduledAt = firstScheduledAt.AddDays(1);

        await store.UpsertAsync("jarvis", "daily-briefing", firstScheduledAt, firstScheduledAt.AddMinutes(1), CancellationToken.None);
        await store.UpsertAsync("jarvis", "daily-briefing", secondScheduledAt, secondScheduledAt.AddMinutes(1), CancellationToken.None);

        var states = await store.GetStatesAsync(CancellationToken.None);
        Assert.True(states.TryGetValue(("jarvis", "daily-briefing"), out var state));
        Assert.Equal(secondScheduledAt, state!.LastScheduledAt);
        Assert.Equal(secondScheduledAt.AddMinutes(1), state.LastEnqueuedAt);
    }
}
