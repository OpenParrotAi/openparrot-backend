using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class SecurityAuditOutboxTests(PostgresFixture postgres)
{
    [Fact]
    public void HealthTransitions_UseConfiguredAgesAndStorageThresholds()
    {
        var policy = new OpenParrotAuditOutboxPolicyOptions(1, 10, 1, 2, 2, 30, 300, 3600, 1000, 1_000_000);
        Assert.Equal("healthy", OpenParrotAuditOutboxHealth.Evaluate(1, 100, 299, policy));
        Assert.Equal("warning", OpenParrotAuditOutboxHealth.Evaluate(1, 100, 300, policy));
        Assert.Equal("unhealthy", OpenParrotAuditOutboxHealth.Evaluate(1, 100, 3600, policy));
        Assert.Equal("unhealthy", OpenParrotAuditOutboxHealth.Evaluate(1001, 100, 0, policy));
        Assert.Equal("unhealthy", OpenParrotAuditOutboxHealth.Evaluate(1, 1_000_001, 0, policy));
    }

    [Fact]
    public async Task SettingsCriticalMutation_AndAuditEvent_RollBackTogether()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("settings-audit-rollback");
        var options = new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(connection).Options;
        await using (var db = new SettingsDbContext(options))
        {
            await db.Database.MigrateAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.ProviderSettings.Add(new ProviderSettingsEntity
            {
                Provider = "OpenAI",
                ApiKeyCiphertext = "must-not-appear-in-audit",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
            var audit = Assert.Single(await db.SecurityAuditOutbox.AsNoTracking().ToListAsync());
            Assert.Equal("CriticalSettingsMutation", audit.Action);
            Assert.DoesNotContain("must-not-appear", audit.Details, StringComparison.Ordinal);
            await transaction.RollbackAsync();
        }

        await using var verification = new SettingsDbContext(options);
        Assert.Empty(await verification.ProviderSettings.ToListAsync());
        Assert.Empty(await verification.SecurityAuditOutbox.ToListAsync());
    }

    [Fact]
    public async Task CrossServiceErasureAudit_IsIdempotent_AndHasNoUserReference()
    {
        var routeConnection = await postgres.CreateDatabaseConnectionStringAsync("route-erasure-audit");
        var routeOptions = new DbContextOptionsBuilder<RouteDbContext>().UseNpgsql(routeConnection).Options;
        await using (var routeDb = new RouteDbContext(routeOptions))
        {
            await routeDb.Database.MigrateAsync();
            var handler = new OpenParrot.Route.Services.UserErasureHandler(routeDb);
            var request = new UserErasureDispatchRequest("job-1", "user-1", "erased-a1b2", 100);
            await handler.EraseAsync(request, CancellationToken.None);
            await handler.EraseAsync(request, CancellationToken.None);
            var audit = Assert.Single(await routeDb.SecurityAuditOutbox.AsNoTracking().ToListAsync());
            Assert.Null(audit.UserId);
            Assert.DoesNotContain("user-1", audit.Details, StringComparison.Ordinal);
        }

        var settingsConnection = await postgres.CreateDatabaseConnectionStringAsync("settings-erasure-audit");
        var settingsOptions = new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(settingsConnection).Options;
        await using var settingsDb = new SettingsDbContext(settingsOptions);
        await settingsDb.Database.MigrateAsync();
        var settingsHandler = new OpenParrot.Settings.Services.UserErasureHandler(settingsDb);
        var settingsRequest = new UserErasureDispatchRequest("job-1", "user-1", "erased-a1b2", 100);
        await settingsHandler.EraseAsync(settingsRequest, CancellationToken.None);
        await settingsHandler.EraseAsync(settingsRequest, CancellationToken.None);
        var settingsAudit = Assert.Single(await settingsDb.SecurityAuditOutbox.AsNoTracking().ToListAsync());
        Assert.Null(settingsAudit.UserId);
        Assert.DoesNotContain("user-1", settingsAudit.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RouteRelay_RetriesThenDeadLetters_AndSessionDeduplicatesEventId()
    {
        var routeConnection = await postgres.CreateDatabaseConnectionStringAsync("route-audit-relay");
        var routeOptions = new DbContextOptionsBuilder<RouteDbContext>().UseNpgsql(routeConnection).Options;
        await using (var seed = new RouteDbContext(routeOptions))
        {
            await seed.Database.MigrateAsync();
            seed.SecurityAuditOutbox.Add(new RouteSecurityAuditOutboxEntity
            {
                EventId = "event-1", Scope = "erasure", Action = "EraseUserData", Status = "success",
                Details = "sanitized", CreatedAt = DateTimeOffset.UtcNow, NextAttemptAt = DateTimeOffset.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        var services = new ServiceCollection()
            .AddDbContext<RouteDbContext>(options => options.UseNpgsql(routeConnection))
            .BuildServiceProvider();
        var clock = new AdjustableTimeProvider(DateTimeOffset.UtcNow.AddMinutes(1));
        var relay = new RouteSecurityAuditOutboxRelay(
            services.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(new HttpClient(new StatusHandler(HttpStatusCode.ServiceUnavailable))),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:SessionBaseUrl"] = "http://session.test"
            }).Build(),
            new OpenParrotAuditOutboxPolicyOptions(1, 10, 1, 2, 2, 30, 300, 3600, 1_000, 1_000_000),
            clock,
            NullLogger<RouteSecurityAuditOutboxRelay>.Instance);

        await relay.RelayOnceAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(2));
        await relay.RelayOnceAsync(CancellationToken.None);
        await using (var verify = new RouteDbContext(routeOptions))
        {
            var deadLetter = Assert.Single(await verify.SecurityAuditOutbox.AsNoTracking().ToListAsync());
            Assert.Equal(2, deadLetter.AttemptCount);
            Assert.NotNull(deadLetter.DeadLetteredAt);
            Assert.Equal("audit_delivery_failed", deadLetter.LastErrorCode);
        }

        var sessionConnection = await postgres.CreateDatabaseConnectionStringAsync("session-audit-dedup");
        var sessionOptions = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(sessionConnection).Options;
        await using var sessionDb = new SessionDbContext(sessionOptions);
        await sessionDb.Database.MigrateAsync();
        var store = new SessionStore(sessionDb);
        var auditEvent = new AuditEvent("same-event", "route", "erasure", "EraseUserData", null, "erased-a1b2", "success", "sanitized", DateTimeOffset.UtcNow);
        await store.AddAuditEventAsync(auditEvent, CancellationToken.None);
        await store.AddAuditEventAsync(auditEvent, CancellationToken.None);
        Assert.Single(await sessionDb.AuditEvents.AsNoTracking().ToListAsync());
    }

    private sealed class StaticHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(OpenParrotSecurity.InternalClientName, name);
            return client;
        }
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan duration) => current += duration;
    }
}
