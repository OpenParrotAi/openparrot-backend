using Microsoft.EntityFrameworkCore;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class UserUsageLimitServiceTests(PostgresFixture postgres)
{
    [Fact]
    public async Task GetStatusAsync_DefaultsToUnlimited()
    {
        await using var fixture = await UserUsageLimitFixture.CreateAsync(postgres);

        var status = await fixture.Service.GetStatusAsync("user-1", CancellationToken.None);

        Assert.Equal(UserUsageLimitKind.Unlimited, status.Kind);
        Assert.Equal(UserUsageLimitState.Unlimited, status.State);
        Assert.Null(status.UsageRatio);
        Assert.Equal(0, status.TotalTokens);
    }

    [Fact]
    public async Task GetStatusAsync_CountsCurrentMonthUsageAcrossAgentsAndExcludesOtherPeriods()
    {
        await using var fixture = await UserUsageLimitFixture.CreateAsync(postgres);
        var now = DateTimeOffset.UtcNow;

        await fixture.Service.UpsertAsync("user-1", new UserUsageLimitUpsert(UserUsageLimitKind.Tokens, TokenLimit: 100), CancellationToken.None);
        fixture.AddUsage("user-1", "agent-a", now.AddMinutes(-30), inputTokens: 30, outputTokens: 10, cost: 0.10m);
        fixture.AddUsage("user-1", "agent-b", now.AddMinutes(-20), inputTokens: 20, outputTokens: 5, cost: 0.05m, channel: ChannelKind.Schedule);
        fixture.AddUsage("user-1", "agent-a", now.AddMonths(-1), inputTokens: 500, outputTokens: 500, cost: 5m);
        fixture.AddUsage("user-2", "agent-a", now.AddMinutes(-10), inputTokens: 500, outputTokens: 500, cost: 5m);
        await fixture.Db.SaveChangesAsync();

        var status = await fixture.Service.GetStatusAsync("user-1", CancellationToken.None);

        Assert.Equal(UserUsageLimitKind.Tokens, status.Kind);
        Assert.Equal(UserUsageLimitState.Normal, status.State);
        Assert.Equal(50, status.InputTokens);
        Assert.Equal(15, status.OutputTokens);
        Assert.Equal(65, status.TotalTokens);
        Assert.Equal(35, status.RemainingTokens);
        Assert.Equal(0.65m, status.UsageRatio);
    }

    [Fact]
    public async Task ResetAsync_StartsCurrentMonthPeriodAtManualReset()
    {
        await using var fixture = await UserUsageLimitFixture.CreateAsync(postgres);
        var now = DateTimeOffset.UtcNow;

        await fixture.Service.UpsertAsync("user-1", new UserUsageLimitUpsert(UserUsageLimitKind.Tokens, TokenLimit: 100), CancellationToken.None);
        fixture.AddUsage("user-1", "agent-a", now.AddMinutes(-20), inputTokens: 90, outputTokens: 0, cost: 0.5m);
        await fixture.Db.SaveChangesAsync();

        var resetStatus = await fixture.Service.ResetAsync("user-1", CancellationToken.None);
        Assert.NotNull(resetStatus.LastManualResetAt);
        Assert.Equal(0, resetStatus.TotalTokens);

        fixture.AddUsage("user-1", "agent-a", resetStatus.LastManualResetAt!.Value.AddSeconds(1), inputTokens: 9, outputTokens: 1, cost: 0.01m);
        await fixture.Db.SaveChangesAsync();

        var status = await fixture.Service.GetStatusAsync("user-1", CancellationToken.None);

        Assert.Equal(resetStatus.LastManualResetAt, status.PeriodStartUtc);
        Assert.Equal(10, status.TotalTokens);
        Assert.Equal(90, status.RemainingTokens);
    }

    [Fact]
    public async Task GetStatusAsync_EvaluatesUsdLimitsAndPartialCosts()
    {
        await using var fixture = await UserUsageLimitFixture.CreateAsync(postgres);
        var now = DateTimeOffset.UtcNow;

        await fixture.Service.UpsertAsync("user-1", new UserUsageLimitUpsert(UserUsageLimitKind.Money, MoneyLimit: 1m), CancellationToken.None);
        fixture.AddUsage("user-1", "agent-a", now.AddMinutes(-30), inputTokens: 30, outputTokens: 10, cost: 0.80m);
        fixture.AddUsage("user-1", "agent-b", now.AddMinutes(-20), inputTokens: 10, outputTokens: 5, cost: null);
        await fixture.Db.SaveChangesAsync();

        var status = await fixture.Service.GetStatusAsync("user-1", CancellationToken.None);

        Assert.Equal(UserUsageLimitKind.Money, status.Kind);
        Assert.Equal(UserUsageLimitState.Warning, status.State);
        Assert.Equal(0.80m, status.EstimatedCost);
        Assert.Equal(0.20m, status.RemainingAmount);
        Assert.Equal(0.80m, status.UsageRatio);
        Assert.True(status.HasPartialCost);
    }

    [Fact]
    public async Task EvaluateAndNotifyAsync_CreatesThresholdNotificationsOncePerPeriod()
    {
        await using var fixture = await UserUsageLimitFixture.CreateAsync(postgres);
        var now = DateTimeOffset.UtcNow;

        await fixture.Service.UpsertAsync("user-1", new UserUsageLimitUpsert(UserUsageLimitKind.Tokens, TokenLimit: 100), CancellationToken.None);
        fixture.AddUsage("user-1", "agent-a", now.AddMinutes(-30), inputTokens: 80, outputTokens: 0, cost: 0.1m);
        await fixture.Db.SaveChangesAsync();

        await fixture.Service.EvaluateAndNotifyAsync("user-1", CancellationToken.None);
        await fixture.Service.EvaluateAndNotifyAsync("user-1", CancellationToken.None);

        Assert.Equal(1, await fixture.Db.UserNotifications.CountAsync(x => x.UserId == "user-1" && x.Source == "usage_limits"));

        fixture.AddUsage("user-1", "agent-b", now.AddMinutes(-20), inputTokens: 25, outputTokens: 0, cost: 0.1m);
        await fixture.Db.SaveChangesAsync();

        await fixture.Service.EvaluateAndNotifyAsync("user-1", CancellationToken.None);
        await fixture.Service.EvaluateAndNotifyAsync("user-1", CancellationToken.None);

        var notifications = await fixture.Db.UserNotifications
            .Where(x => x.UserId == "user-1" && x.Source == "usage_limits")
            .OrderBy(x => x.Severity)
            .ToListAsync();
        Assert.Equal(2, notifications.Count);
        Assert.Contains(notifications, x => x.Severity == "warning");
        Assert.Contains(notifications, x => x.Severity == "error");
    }

    private sealed class UserUsageLimitFixture : IAsyncDisposable
    {
        private UserUsageLimitFixture(SessionDbContext db)
        {
            Db = db;
            Service = new UserUsageLimitService(db);
        }

        public SessionDbContext Db { get; }
        public UserUsageLimitService Service { get; }

        public static async Task<UserUsageLimitFixture> CreateAsync(PostgresFixture postgres)
        {
            var connectionString = await postgres.CreateDatabaseConnectionStringAsync("usage-limit");
            var options = new DbContextOptionsBuilder<SessionDbContext>()
                .UseNpgsql(connectionString)
                .Options;
            var db = new SessionDbContext(options);
            await db.Database.MigrateAsync();
            return new UserUsageLimitFixture(db);
        }

        public void AddUsage(
            string userId,
            string agentId,
            DateTimeOffset occurredAt,
            int inputTokens,
            int outputTokens,
            decimal? cost,
            ChannelKind channel = ChannelKind.App)
        {
            Db.UsageRecords.Add(new UsageRecordEntity
            {
                UsageId = Guid.NewGuid().ToString("N"),
                RunId = Guid.NewGuid().ToString("N"),
                AgentId = agentId,
                UserId = userId,
                Channel = (int)channel,
                Provider = "OpenAI",
                Model = "gpt-test",
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
                EstimatedCost = cost,
                OccurredAt = occurredAt.ToUniversalTime()
            });
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
        }
    }
}
