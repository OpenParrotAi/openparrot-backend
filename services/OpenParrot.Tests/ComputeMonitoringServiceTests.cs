using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class ComputeMonitoringServiceTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Ingestion_IsIdempotent_AlertsRecover_AndShortRunsOverlapTheWindow()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("compute_monitoring");
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options;
        await using var db = new SessionDbContext(options);
        await db.Database.MigrateAsync();
        var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 8, 16, 10, 0, 0, TimeSpan.Zero));
        var settings = CreateSettingsClient();
        var service = new ComputeMonitoringService(db, settings, clock, P2PolicyTestValues.SessionPolicy());

        db.Runs.Add(new RunEntity
        {
            RunId = "short-run", UserId = "user-1", AgentId = "agent-1", Channel = (int)ChannelKind.App,
            Status = (int)RunStatus.Completed, CreatedAt = clock.GetUtcNow().AddSeconds(20), StartedAt = clock.GetUtcNow().AddSeconds(20),
            CompletedAt = clock.GetUtcNow().AddSeconds(30), CorrelationId = "correlation-1"
        });
        await db.SaveChangesAsync();

        for (var index = 0; index < 3; index++)
        {
            var result = await service.IngestAsync(Batch($"high-{index}", clock.GetUtcNow().AddMinutes(index), 85), CancellationToken.None);
            Assert.True(result.Created);
        }
        var duplicate = await service.IngestAsync(Batch("high-2", clock.GetUtcNow().AddMinutes(2), 85), CancellationToken.None);
        Assert.False(duplicate.Created);
        Assert.Equal(3, await db.MonitoringSampleBatches.CountAsync());

        var active = await service.ListAlertsAsync("admin-1", false, 100, CancellationToken.None);
        var opened = Assert.Single(active.Alerts, alert => alert.Metric == "cpu" && alert.Transition == ComputeAlertTransition.Opened);
        Assert.Equal(ComputeAlertSeverity.Warning, opened.Severity);
        Assert.Null(opened.AcknowledgedAt);
        Assert.NotNull(await service.AcknowledgeAlertAsync(opened.EventId, "admin-1", CancellationToken.None));
        Assert.Null(Assert.Single((await service.ListAlertsAsync("admin-2", false, 100, CancellationToken.None)).Alerts, alert => alert.EventId == opened.EventId).AcknowledgedAt);

        var computeWindowStart = clock.GetUtcNow();
        clock.Set(clock.GetUtcNow().AddMinutes(10));
        var activity = await service.GetActivityAsync(computeWindowStart, computeWindowStart.AddMinutes(1), null, null, null, null, 50, CancellationToken.None);
        Assert.Equal("short-run", Assert.Single(activity).RunId);

        for (var index = 0; index < 3; index++)
            await service.IngestAsync(Batch($"low-{index}", clock.GetUtcNow().AddMinutes(3 + index), 20), CancellationToken.None);
        var history = await service.ListAlertsAsync("admin-1", false, 100, CancellationToken.None);
        Assert.Contains(history.Alerts, alert => alert.Metric == "cpu" && alert.Transition == ComputeAlertTransition.Recovered);

        clock.Set(clock.GetUtcNow().AddHours(49));
        Assert.True(await service.CleanupAsync(CancellationToken.None) > 0);
        Assert.Empty(await db.MonitoringSampleBatches.ToListAsync());
        Assert.Empty((await service.ListAlertsAsync("admin-1", false, 100, CancellationToken.None)).Alerts);
    }

    [Fact]
    public async Task CollectorStaleness_WaitsForThreeIntervals_AndUsesElapsedTimeWording()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("compute_monitoring_staleness");
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options;
        await using var db = new SessionDbContext(options);
        await db.Database.MigrateAsync();
        var startedAt = new DateTimeOffset(2026, 8, 16, 10, 0, 0, TimeSpan.Zero);
        var clock = new AdjustableTimeProvider(startedAt);
        var service = new ComputeMonitoringService(db, CreateSettingsClient(), clock, P2PolicyTestValues.SessionPolicy());

        await service.IngestAsync(Batch("collector-current", startedAt, 20), CancellationToken.None);

        clock.Set(startedAt.AddSeconds(61));
        for (var check = 0; check < 3; check++)
            await service.CheckCollectorStalenessAsync(CancellationToken.None);
        Assert.DoesNotContain((await service.ListAlertsAsync("admin-1", false, 100, CancellationToken.None)).Alerts,
            alert => alert.Metric == "collector");

        clock.Set(startedAt.AddSeconds(181));
        await service.CheckCollectorStalenessAsync(CancellationToken.None);
        var opened = Assert.Single((await service.ListAlertsAsync("admin-1", false, 100, CancellationToken.None)).Alerts,
            alert => alert.Metric == "collector" && alert.Transition == ComputeAlertTransition.Opened);
        Assert.Equal("Stack collector is stale", opened.Title);
        Assert.Equal(181d, opened.Value);
        Assert.Equal(180d, opened.Threshold);
        Assert.Contains("stale after 180 seconds", opened.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("reached 100", opened.Message, StringComparison.Ordinal);

        await service.IngestAsync(Batch("collector-recovered", clock.GetUtcNow(), 20), CancellationToken.None);
        for (var check = 0; check < 3; check++)
            await service.CheckCollectorStalenessAsync(CancellationToken.None);
        var recovered = Assert.Single((await service.ListAlertsAsync("admin-1", false, 100, CancellationToken.None)).Alerts,
            alert => alert.Metric == "collector" && alert.Transition == ComputeAlertTransition.Recovered);
        Assert.Equal("Stack collector recovered", recovered.Title);
        Assert.Contains("Compute samples resumed", recovered.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollectorStaleness_WithoutAnySamples_RequiresThreeChecks()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("compute_monitoring_staleness_empty");
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options;
        await using var db = new SessionDbContext(options);
        await db.Database.MigrateAsync();
        var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 8, 16, 10, 0, 0, TimeSpan.Zero));
        var service = new ComputeMonitoringService(db, CreateSettingsClient(), clock, P2PolicyTestValues.SessionPolicy());

        for (var check = 0; check < 2; check++)
            await service.CheckCollectorStalenessAsync(CancellationToken.None);
        Assert.DoesNotContain((await service.ListAlertsAsync("admin-1", false, 100, CancellationToken.None)).Alerts,
            alert => alert.Metric == "collector");

        await service.CheckCollectorStalenessAsync(CancellationToken.None);
        var opened = Assert.Single((await service.ListAlertsAsync("admin-1", false, 100, CancellationToken.None)).Alerts,
            alert => alert.Metric == "collector");
        Assert.Equal(180d, opened.Value);
        Assert.Equal(180d, opened.Threshold);
    }

    [Fact]
    public async Task ActivityAndAlerts_UseStableOpaqueCursorPagination()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("compute_monitoring_cursors");
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options;
        await using var db = new SessionDbContext(options);
        await db.Database.MigrateAsync();
        var now = new DateTimeOffset(2026, 8, 16, 10, 0, 0, TimeSpan.Zero);
        var clock = new AdjustableTimeProvider(now);
        var service = new ComputeMonitoringService(db, CreateSettingsClient(), clock, P2PolicyTestValues.SessionPolicy());

        db.Runs.AddRange(Enumerable.Range(1, 3).Select(index => new RunEntity
        {
            RunId = $"run-{index}", UserId = "user-1", AgentId = "agent-1", Channel = (int)ChannelKind.App,
            Status = (int)RunStatus.Completed, CreatedAt = now.AddMinutes(-index), CompletedAt = now.AddMinutes(-index).AddSeconds(30)
        }));
        db.MonitoringAlertEvents.AddRange(Enumerable.Range(1, 3).Select(index => new MonitoringAlertEventEntity
        {
            EventId = $"event-{index}", AlertKey = $"service:route:cpu:{index}", TargetKind = "service", TargetId = "route",
            Metric = "cpu", Severity = (int)ComputeAlertSeverity.Warning, Transition = (int)ComputeAlertTransition.Opened,
            Title = $"alert-{index}", Message = "threshold exceeded", OccurredAt = now.AddMinutes(-index)
        }));
        await db.SaveChangesAsync();

        var activityFirst = await service.GetActivityPageAsync(now.AddHours(-1), now, null, null, null, null, 2, null, CancellationToken.None);
        Assert.Equal(["run-1", "run-2"], activityFirst.Items.Select(item => item.RunId));
        Assert.NotNull(activityFirst.NextCursor);
        var activitySecond = await service.GetActivityPageAsync(now.AddHours(-1), now, null, null, null, null, 2, activityFirst.NextCursor, CancellationToken.None);
        Assert.Equal("run-3", Assert.Single(activitySecond.Items).RunId);
        Assert.Null(activitySecond.NextCursor);

        var alertFirst = await service.ListAlertsAsync("admin-1", false, 2, null, CancellationToken.None);
        Assert.Equal(["event-1", "event-2"], alertFirst.Items.Select(item => item.EventId));
        Assert.NotNull(alertFirst.NextCursor);
        var alertSecond = await service.ListAlertsAsync("admin-1", false, 2, alertFirst.NextCursor, CancellationToken.None);
        Assert.Equal("event-3", Assert.Single(alertSecond.Items).EventId);
        Assert.Null(alertSecond.NextCursor);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.GetActivityPageAsync(now.AddHours(-1), now, null, null, null, null, 2, "malformed", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.ListAlertsAsync("admin-1", false, 2, "malformed", CancellationToken.None));
    }

    private static MonitoringSettingsClient CreateSettingsClient()
    {
        var factory = new StaticHttpClientFactory(new HttpClient(new SettingsHandler()));
        return new MonitoringSettingsClient(factory, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:SettingsBaseUrl"] = "http://settings.test"
        }).Build(), NullLogger<MonitoringSettingsClient>.Instance);
    }

    private static MonitoringSampleBatchSubmission Batch(string id, DateTimeOffset at, double cpu) => new(
        id, "deployment", "collector", at, 8, 16_000_000_000,
        [new MonitoringServiceSampleSubmission("route", "route-1", "0123456789ab", "running", "healthy", cpu, cpu / 100,
            1_000, 10_000, 10, 10, 1, 2, 3, 4, 100, 200, 300, 400, 0, at.AddHours(-1))],
        [new MonitoringFilesystemSampleSubmission("docker-root", "Docker backing filesystem", 100, 60, 40, 40)]);

    private sealed class StaticHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) { Assert.Equal(OpenParrotSecurity.InternalClientName, name); return client; }
    }

    private sealed class SettingsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(MonitoringSettingsClient.Defaults())
            });
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Set(DateTimeOffset value) => _now = value;
    }
}
