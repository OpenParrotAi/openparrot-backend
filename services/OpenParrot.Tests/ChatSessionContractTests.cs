using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ChatSessionContractTests
{
    [Fact]
    public void TitleGenerationIsBoundedAndNormalizesUnicodeWhitespace()
    {
        Assert.Equal("A useful title", SessionStore.GenerateChatTitle(" \tA\nuseful\u00a0title \r"));
        Assert.Equal(60, SessionStore.GenerateChatTitle(string.Concat(Enumerable.Repeat("😀", 100))).EnumerateRunes().Count());
    }

    [Fact]
    public void SessionIdentitySurvivesQueueJsonAndLegacyRequestsRemainCompatible()
    {
        var request = new AgentRequest("agent", "user", "text", ChannelKind.App, DateTimeOffset.UtcNow,
            ChatSessionId: "chat", DelegationParent: new("owner", "run", "tool", "text", ChatSessionId: "chat"));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var roundTrip = JsonSerializer.Deserialize<AgentRequest>(JsonSerializer.Serialize(request, options), options)!;
        Assert.Equal("chat", roundTrip.ChatSessionId);
        Assert.Equal("chat", roundTrip.DelegationParent!.ChatSessionId);
        Assert.Null(JsonSerializer.Deserialize<AgentRequest>("""{"agentId":"agent","userId":"user","message":"text","channel":1,"requestedAt":"2026-09-25T10:00:00Z"}""", options)!.ChatSessionId);
        Assert.Equal("", ChatSessionQuery.For(null));
        Assert.Equal("&chatSessionId=a%26userId%3Dother", ChatSessionQuery.For("a&userId=other"));
    }

    [Fact]
    public void DatabaseModelsMatchCommittedMigrations()
    {
        using var session = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql("Host=localhost;Database=metadata;Username=metadata").Options);
        using var route = new RouteDbContext(new DbContextOptionsBuilder<RouteDbContext>().UseNpgsql("Host=localhost;Database=metadata;Username=metadata").Options);
        Assert.False(session.Database.HasPendingModelChanges());
        Assert.False(route.Database.HasPendingModelChanges());
    }
}
