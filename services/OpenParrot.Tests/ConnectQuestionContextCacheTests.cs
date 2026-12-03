using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ConnectQuestionContextCacheTests
{
    [Fact]
    public void Put_AndGet_RoundTripsTheEntry()
    {
        var cache = new ConnectQuestionContextCache(NullLogger<ConnectQuestionContextCache>.Instance);
        var entry = NewEntry("q1", "run-1", ChannelKind.App);
        cache.Put(entry);

        var retrieved = cache.Get("q1");
        Assert.NotNull(retrieved);
        Assert.Equal("q1", retrieved!.QuestionId);
        Assert.Equal("run-1", retrieved.RunId);
        Assert.Equal(ChannelKind.App, retrieved.Channel);
    }

    [Fact]
    public void Put_OverwritesExistingEntry()
    {
        var cache = new ConnectQuestionContextCache(NullLogger<ConnectQuestionContextCache>.Instance);
        cache.Put(NewEntry("q1", "run-1", ChannelKind.App));
        cache.Put(NewEntry("q1", "run-2", ChannelKind.App));

        var retrieved = cache.Get("q1");
        Assert.Equal("run-2", retrieved!.RunId);
        Assert.Equal(ChannelKind.App, retrieved.Channel);
    }

    [Fact]
    public void Get_ReturnsNullForUnknownId()
    {
        var cache = new ConnectQuestionContextCache(NullLogger<ConnectQuestionContextCache>.Instance);
        Assert.Null(cache.Get("missing"));
    }

    [Fact]
    public void Remove_DeletesEntry()
    {
        var cache = new ConnectQuestionContextCache(NullLogger<ConnectQuestionContextCache>.Instance);
        cache.Put(NewEntry("q1", "run-1", ChannelKind.App));
        cache.Remove("q1");
        Assert.Null(cache.Get("q1"));
    }

    [Fact]
    public void ExpiredEntry_IsSwept()
    {
        var cache = new ConnectQuestionContextCache(NullLogger<ConnectQuestionContextCache>.Instance);
        var entry = NewEntry("q1", "run-1", ChannelKind.App, expiresAt: DateTimeOffset.UtcNow.AddSeconds(-1));
        cache.Put(entry);
        Assert.Null(cache.Get("q1"));
    }

    [Fact]
    public void ResolveTtl_UsesConfiguredCacheTtl_IgnoringQuestionTimeout()
    {
        // The TTL is a cache-freshness knob only: questions are durable and the
        // answer path falls through to Route on a miss, so the deprecated
        // question TimeoutMs must not influence it.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:UserQuestion:TimeoutMs"] = "120000",
                ["OpenParrot:UserQuestion:ContextCacheTtlSeconds"] = "300"
            })
            .Build();
        var ttl = ConnectQuestionContextCache.ResolveTtl(config);
        Assert.Equal(TimeSpan.FromSeconds(300), ttl);
    }

    [Fact]
    public void ResolveTtl_FallsBackToFifteenMinutesWhenUnset()
    {
        var config = new ConfigurationBuilder().Build();
        var ttl = ConnectQuestionContextCache.ResolveTtl(config);
        Assert.Equal(TimeSpan.FromMinutes(15), ttl);
    }

    private static PendingChannelQuestion NewEntry(string questionId, string runId, ChannelKind channel, DateTimeOffset? expiresAt = null)
    {
        return new PendingChannelQuestion(
            QuestionId: questionId,
            RunId: runId,
            AgentId: "jarvis",
            UserId: "u1",
            Channel: channel,
            Headers: ["Confirm"],
            ExpiresAt: expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(5));
    }
}
