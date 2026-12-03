using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class HistoryCompressionRouteGateTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Gate_BlocksOnlyMatchingConversation_AndAllowsCompressionWorkItem()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("route");
        var options = new DbContextOptionsBuilder<RouteDbContext>().UseNpgsql(connection).Options;
        await using var db = new RouteDbContext(options);
        await db.Database.MigrateAsync();
        var queue = new RouteQueue(db);
        await queue.AcquireCompressionGateAsync(
            new HistoryCompressionGateRequest("agent-a", "user-1", ChannelKind.App, "operation-1"),
            CancellationToken.None);

        var locked = await Assert.ThrowsAsync<RouteScopeLockedException>(() => queue.EnqueueAsync(
            Conversation("agent-a", "user-1"), null, CancellationToken.None));
        Assert.Equal("chat_history_compression_in_progress", locked.Code);

        var otherAgent = await queue.EnqueueAsync(Conversation("agent-b", "user-1"), null, CancellationToken.None);
        Assert.False(otherAgent.IsDuplicate);

        var compression = await queue.EnqueueAsync(Conversation("agent-a", "user-1") with
        {
            Purpose = AgentRequestPurpose.HistoryCompression,
            HistoryCompressionOperationId = "operation-1",
            CorrelationId = "operation-1",
            SuppressUserVisibleOutput = true,
            PersistRequestMessageToSession = false,
            LoadConversationHistory = false
        }, null, CancellationToken.None);
        Assert.False(compression.IsDuplicate);
        await queue.ReleaseCompressionGateAsync("operation-1", CancellationToken.None);
    }

    private static AgentRequest Conversation(string agentId, string userId) => new(
        agentId, userId, "hello", ChannelKind.App, DateTimeOffset.UtcNow);
}
