using System.Net;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class TelegramPollingServiceTests
{
    [Fact]
    public void BuildTelegramUpdateCorrelationId_IsStableAndValidForTypingAndRouteCorrelation()
    {
        var first = TelegramPollingService.BuildTelegramUpdateCorrelationId("hacker", 42);
        var second = TelegramPollingService.BuildTelegramUpdateCorrelationId("hacker", 42);
        var differentUpdate = TelegramPollingService.BuildTelegramUpdateCorrelationId("hacker", 43);

        Assert.Equal(first, second);
        Assert.NotEqual(first, differentUpdate);
        Assert.Equal(first, OpenParrotSecurity.NormalizeIdempotencyKey(first));
        Assert.StartsWith("telegram:", first, StringComparison.Ordinal);
    }

    [Fact]
    public void IsTelegramPollingConflict_RecognizesTelegramGetUpdatesConflict()
    {
        Assert.True(TelegramPollingService.IsTelegramPollingConflict(HttpStatusCode.Conflict));
        Assert.False(TelegramPollingService.IsTelegramPollingConflict(HttpStatusCode.BadRequest));
        Assert.False(TelegramPollingService.IsTelegramPollingConflict(HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public void ShouldLogTelegramPollingConflict_ThrottlesPerScope()
    {
        var loggedAtByScope = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var now = DateTimeOffset.Parse("2026-07-05T12:00:00Z");

        Assert.True(TelegramPollingService.ShouldLogTelegramPollingConflict(loggedAtByScope, "main-bot", now));
        Assert.False(TelegramPollingService.ShouldLogTelegramPollingConflict(loggedAtByScope, "main-bot", now.AddSeconds(30)));
        Assert.True(TelegramPollingService.ShouldLogTelegramPollingConflict(loggedAtByScope, "other-bot", now.AddSeconds(30)));
        Assert.True(TelegramPollingService.ShouldLogTelegramPollingConflict(loggedAtByScope, "main-bot", now.AddMinutes(1)));
    }
}
