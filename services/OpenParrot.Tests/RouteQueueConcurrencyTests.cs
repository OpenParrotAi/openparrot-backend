using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

/// <summary>
/// Validates the PostgreSQL <c>FOR UPDATE SKIP LOCKED</c> dequeue: multiple concurrent
/// workers, each on its own connection/transaction, must drain the queue with every item delivered
/// exactly once, enabling horizontal Route scale-out.
/// </summary>
[Collection("postgres")]
public sealed class RouteQueueConcurrencyTests(PostgresFixture postgres)
{
    [Fact]
    public async Task ConcurrentDequeue_WithSkipLocked_DeliversEachItemExactlyOnce()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("routeq");

        await using (var migrateContext = CreateContext(connectionString))
        {
            await migrateContext.Database.MigrateAsync();
        }

        const int itemCount = 50;
        await using (var seedContext = CreateContext(connectionString))
        {
            var queue = new RouteQueue(seedContext);
            for (var i = 0; i < itemCount; i++)
            {
                await queue.EnqueueAsync(
                    new AgentRequest("agent", "user", $"message-{i}", ChannelKind.Web, DateTimeOffset.UtcNow),
                    CancellationToken.None);
            }
        }

        const int workerCount = 8;
        var dequeued = new ConcurrentBag<long>();
        var workers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
        {
            while (true)
            {
                await using var context = CreateContext(connectionString);
                var queue = new RouteQueue(context);
                var item = await queue.DequeueNextAnyAsync(CancellationToken.None);
                if (item is null)
                {
                    break;
                }

                dequeued.Add(item.QueueItemId);
            }
        })).ToArray();

        await Task.WhenAll(workers);

        Assert.Equal(itemCount, dequeued.Count);
        Assert.Equal(itemCount, dequeued.Distinct().Count());

        await using var verifyContext = CreateContext(connectionString);
        Assert.Equal(0, await verifyContext.QueueItems.CountAsync(x => x.ProcessGeneration == null));
        Assert.Equal(itemCount, await verifyContext.QueueItems.CountAsync(x => x.ProcessGeneration != null));
    }

    private static RouteDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<RouteDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        return new RouteDbContext(options);
    }
}
