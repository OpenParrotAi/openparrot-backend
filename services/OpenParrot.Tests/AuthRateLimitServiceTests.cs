using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Identity.Data;
using OpenParrot.Identity.Services;
using Xunit;

namespace OpenParrot.Tests;

public sealed class AuthRateLimitServiceTests
{
    [Fact]
    public async Task AcquireAsync_FailsClosed_WhenPostgresIsUnavailable()
    {
        var dbOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=missing;Username=missing;Password=missing;Timeout=1;Command Timeout=1")
            .Options;
        await using var db = new IdentityDbContext(dbOptions);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(P2PolicyTestValues.AuthRateLimitSettings())
            .Build();
        var limiter = new AuthRateLimitService(
            db,
            AuthRateLimitOptions.Load(configuration),
            TimeProvider.System,
            NullLogger<AuthRateLimitService>.Instance);

        var lease = await limiter.AcquireAsync(AuthRateLimitPolicies.LoginSource, "test-source", CancellationToken.None);

        Assert.Equal(AuthRateLimitDecision.Unavailable, lease.Decision);
    }
}
