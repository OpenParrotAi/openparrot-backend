using OpenParrot.Connect.Services;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class EmailPollingServiceTests
{
    [Fact]
    public void BuildEmailInboundCorrelationId_IsStableAndValidForRouteIdempotency()
    {
        var first = EmailPollingService.BuildEmailInboundCorrelationId("primary", 42, "jarvis");
        var second = EmailPollingService.BuildEmailInboundCorrelationId("primary", 42, "jarvis");
        var differentUid = EmailPollingService.BuildEmailInboundCorrelationId("primary", 43, "jarvis");

        Assert.Equal(first, second);
        Assert.NotEqual(first, differentUid);
        Assert.Equal(first, OpenParrotSecurity.NormalizeIdempotencyKey(first));
        Assert.StartsWith("email:", first, StringComparison.Ordinal);
    }
}