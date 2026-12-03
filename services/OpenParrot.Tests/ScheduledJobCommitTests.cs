using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Jobs;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class ScheduledJobCommitTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnqueueWithCallerTransaction_LeavesCommitAndRollbackToCaller(bool commit)
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("scheduler-transaction-owner");
        var options = new DbContextOptionsBuilder<RouteDbContext>().UseNpgsql(connection).Options;
        await using var db = new RouteDbContext(options);
        await db.Database.MigrateAsync();
        var queue = new RouteQueue(db);
        var request = new AgentRequest("jarvis", "scheduler-test-user", "Test message",
            ChannelKind.Schedule, DateTimeOffset.UtcNow, JobId: "briefing");
        await using var transaction = await db.Database.BeginTransactionAsync();
        var first = await queue.EnqueueAsync(request, "scheduled-test-key", CancellationToken.None);
        var second = await queue.EnqueueAsync(request, "scheduled-test-key", CancellationToken.None);
        Assert.False(first.IsDuplicate);
        Assert.True(second.IsDuplicate);
        Assert.Same(transaction, db.Database.CurrentTransaction);
        await using var observer = new RouteDbContext(options);
        Assert.Equal(0, await observer.QueueItems.CountAsync());
        Assert.Equal(0, await observer.RouteIdempotencyRecords.CountAsync());
        if (commit)
            await transaction.CommitAsync();
        else
            await transaction.RollbackAsync();
        Assert.Equal(commit ? 1 : 0, await observer.QueueItems.CountAsync());
        Assert.Equal(commit ? 1 : 0, await observer.RouteIdempotencyRecords.CountAsync());
    }

    [Fact]
    public async Task StopDuringStateSave_RollsBackQueueAndRetriesOnceAfterRestart()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("scheduler-commit");
        var now = DateTimeOffset.UtcNow;
        var occurrence = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);
        var previous = occurrence.AddMinutes(-1);
        var blocker = new StateSaveBlocker();
        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(connection).AddInterceptors(blocker));
        services.AddScoped<RouteQueue>();
        services.AddScoped<ScheduledJobStateStore>();
        await using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<ScheduledJobStateStore>()
                .UpsertAsync("jarvis", "briefing", previous, previous, CancellationToken.None);
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["OpenParrot:Jobs:Scheduler:PollIntervalSeconds"] = "1" }).Build();
        var job = new AgentJobDefinition("jarvis", "briefing", "Briefing", "Test",
            $"{occurrence.Minute} {occurrence.Hour} {occurrence.Day} {occurrence.Month} *",
            "Test message", true, CreatorUserId: "scheduler-test-user");
        var registry = new FixedRegistry(new AgentJobRegistrySnapshot(
            new Dictionary<string, IReadOnlyList<AgentJobDefinition>> { ["jarvis"] = [job] }, []));
        JobSchedulerService Scheduler() => new(provider.GetRequiredService<IServiceScopeFactory>(),
            configuration, registry, NullLogger<JobSchedulerService>.Instance);

        blocker.Armed = true;
        using (var scheduler = Scheduler())
        {
            await scheduler.StartAsync(CancellationToken.None);
            try
            {
                await blocker.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                await scheduler.StopAsync(CancellationToken.None);
            }
        }
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Equal(0, await db.QueueItems.CountAsync());
            Assert.Equal(previous, (await db.ScheduledJobStates.SingleAsync()).LastScheduledAt);
        }

        blocker.Armed = false;
        using (var restarted = Scheduler())
        {
            await restarted.StartAsync(CancellationToken.None);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (true)
                {
                    using var scope = provider.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
                    if (await db.ScheduledJobStates.AnyAsync(x => x.LastScheduledAt == occurrence, deadline.Token))
                    {
                        var queued = Assert.Single(await db.QueueItems.ToListAsync(deadline.Token));
                        Assert.Equal(occurrence, queued.RequestedAt);
                        Assert.Equal("scheduler-test-user", queued.UserId);
                        break;
                    }
                    await Task.Delay(25, deadline.Token);
                }
            }
            finally
            {
                await restarted.StopAsync(CancellationToken.None);
            }
        }
    }

    private sealed class FixedRegistry(AgentJobRegistrySnapshot snapshot) : IJobRegistry
    {
        public AgentJobRegistrySnapshot GetSnapshot() => snapshot;
    }

    private sealed class StateSaveBlocker : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<ScheduledJobStateEntity>()
                    .Any(entry => entry.State == EntityState.Modified))
            {
                Reached.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return result;
        }
    }
}
