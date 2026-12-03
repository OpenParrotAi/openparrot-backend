using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Http.Json;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Jobs;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class JobSchedulerServiceTests(PostgresFixture postgres)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void GetOccurrences_UsesBerlinWinterOffset()
    {
        var cron = Cronos.CronExpression.Parse("0 6 * * *", Cronos.CronFormat.Standard);
        var occurrences = JobScheduleTimeZone.GetOccurrences(
            cron,
            "Europe/Berlin",
            new DateTimeOffset(2026, 1, 15, 4, 59, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 1, 15, 5, 1, 0, TimeSpan.Zero));

        var occurrence = Assert.Single(occurrences);
        Assert.Equal(new DateTimeOffset(2026, 1, 15, 5, 0, 0, TimeSpan.Zero), occurrence);
    }

    [Fact]
    public void GetOccurrences_UsesBerlinSummerOffset()
    {
        var cron = Cronos.CronExpression.Parse("0 6 * * *", Cronos.CronFormat.Standard);
        var occurrences = JobScheduleTimeZone.GetOccurrences(
            cron,
            "Europe/Berlin",
            new DateTimeOffset(2026, 4, 15, 3, 59, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 4, 15, 4, 1, 0, TimeSpan.Zero));

        var occurrence = Assert.Single(occurrences);
        Assert.Equal(new DateTimeOffset(2026, 4, 15, 4, 0, 0, TimeSpan.Zero), occurrence);
    }

    [Fact]
    public void GetOccurrences_ShiftsNonexistentLocalTimeForward_DuringSpringForward()
    {
        var cron = Cronos.CronExpression.Parse("30 2 * * *", Cronos.CronFormat.Standard);
        var occurrences = JobScheduleTimeZone.GetOccurrences(
            cron,
            "Europe/Berlin",
            new DateTimeOffset(2026, 3, 29, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 3, 29, 3, 0, 0, TimeSpan.Zero));

        var occurrence = Assert.Single(occurrences);
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero), occurrence);
    }

    [Fact]
    public void GetOccurrences_FiresAmbiguousLocalTimeOnce_DuringFallBack()
    {
        var cron = Cronos.CronExpression.Parse("30 2 * * *", Cronos.CronFormat.Standard);
        var occurrences = JobScheduleTimeZone.GetOccurrences(
            cron,
            "Europe/Berlin",
            new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 10, 25, 2, 30, 0, TimeSpan.Zero));

        var occurrence = Assert.Single(occurrences);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), occurrence);
    }

    [Fact]
    public void GetOccurrences_ReturnsEmpty_WhenClockMovesBackwardBeforeLastScheduledState()
    {
        var cron = Cronos.CronExpression.Parse("* * * * *", Cronos.CronFormat.Standard);
        var occurrences = JobScheduleTimeZone.GetOccurrences(
            cron,
            null,
            new DateTimeOffset(2026, 4, 5, 8, 10, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 4, 5, 8, 5, 0, TimeSpan.Zero));

        Assert.Empty(occurrences);
    }

    [Fact]
    public async Task Scheduler_EnqueuesDueJob_ExactlyOnceAcrossRestart()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("job-scheduler");
        var agentsRoot = Path.Combine(Path.GetTempPath(), $"openparrot-job-agents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(agentsRoot, "jarvis"));

        var currentMinute = TruncateToMinute(DateTimeOffset.UtcNow);
        var previousMinute = currentMinute.AddMinutes(-1);
        // Keep only the seeded occurrence due, even when the test crosses a minute boundary.
        var schedule = $"{currentMinute.Minute} {currentMinute.Hour} {currentMinute.Day} {currentMinute.Month} *";

        await File.WriteAllTextAsync(Path.Combine(agentsRoot, "jarvis", "agent.json"), JsonSerializer.Serialize(new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow)));

        await File.WriteAllTextAsync(Path.Combine(agentsRoot, "jarvis", "JOBS.md"), $$"""
---
jobs:
  - id: daily-briefing
    name: Daily Briefing
    description: Sends the daily morning briefing.
    schedule: "{{schedule}}"
    message: "Gib mir ein Morning Briefing"
    enabled: true
---
""");

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:RouteConnectionString"] = databaseConnection,
                ["OpenParrot:Agents:ConfigRoot"] = agentsRoot,
                ["OpenParrot:Jobs:Scheduler:PollIntervalSeconds"] = "1",
                ["OpenParrot:Security:InternalApiKey"] = "unit-test-internal-api-key-6c8a1e4f9b2d7530",
                ["OpenParrot:SettingsBaseUrl"] = "http://openparrot-settings"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();
        services.AddScoped<ScheduledJobStateStore>();

        await using (var setupProvider = services.BuildServiceProvider())
        {
            using var scope = setupProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            var stateStore = scope.ServiceProvider.GetRequiredService<ScheduledJobStateStore>();
            await stateStore.UpsertAsync("jarvis", "daily-briefing", previousMinute, previousMinute, CancellationToken.None);
        }

        var httpFactory = new StubHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/jobs")
            {
                return JsonResponse<IReadOnlyList<SettingsJobRecord>>([
                    new SettingsJobRecord(
                        AgentId: "jarvis",
                        JobId: "daily-briefing",
                        Name: "Daily Briefing",
                        Description: "Sends the daily morning briefing.",
                        Schedule: schedule,
                        Message: "Gib mir ein Morning Briefing",
                        Enabled: true,
                        TimeZone: null,
                        UpdatedAt: DateTimeOffset.UtcNow,
                        CreatorUserId: "user-123")
                ]);
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/channels/telegram")
            {
                return JsonResponse(new[] { new TelegramChannelSettingsRecord(
                    ChannelId: "jarvis-telegram",
                    DisplayName: "Jarvis Telegram",
                    Enabled: true,
                    HasBotToken: true,
                    BotTokenPreview: "********oken",
                    PollingEnabled: true,
                    ParseMode: "Markdown",
                    UpdatedAt: DateTimeOffset.UtcNow,
                    AssignedAgentId: "jarvis",
                    AllowedUsers: [new TelegramChannelAllowedUserRecord("user-123", 6181159249, DateTimeOffset.UtcNow)]) });
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });
        var settingsClient = new RouteSettingsClient(config, httpFactory, NullLogger<RouteSettingsClient>.Instance);
        var registry = new SettingsBackedJobRegistry(settingsClient);

        await using var provider = services.BuildServiceProvider();
        var scheduler = new JobSchedulerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            config,
            registry,
            NullLogger<JobSchedulerService>.Instance);

        await scheduler.StartAsync(CancellationToken.None);
        await WaitUntilAsync(async () =>
        {
            await using var assertionProvider = services.BuildServiceProvider();
            using var scope = assertionProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            return await db.QueueItems.AnyAsync();
        }, TimeSpan.FromSeconds(5));
        await scheduler.StopAsync(CancellationToken.None);

        await using (var assertionProvider = services.BuildServiceProvider())
        {
            using var scope = assertionProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            var queueItems = await db.QueueItems.ToListAsync();
            var queued = Assert.Single(queueItems);
            Assert.Equal("jarvis", queued.AgentId);
            Assert.Equal("daily-briefing", queued.JobId);
            Assert.Equal((int)ChannelKind.Schedule, queued.Channel);
            Assert.Equal("user-123", queued.UserId);
        }

        await using var providerAfterRestart = services.BuildServiceProvider();
        var schedulerAfterRestart = new JobSchedulerService(
            providerAfterRestart.GetRequiredService<IServiceScopeFactory>(),
            config,
            registry,
            NullLogger<JobSchedulerService>.Instance);

        await schedulerAfterRestart.StartAsync(CancellationToken.None);
        await Task.Delay(1500);
        await schedulerAfterRestart.StopAsync(CancellationToken.None);

        await using (var assertionProvider = services.BuildServiceProvider())
        {
            using var scope = assertionProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Equal(1, await db.QueueItems.CountAsync());
        }

        Directory.Delete(agentsRoot, recursive: true);
    }

    [Fact]
    public async Task Scheduler_EnqueuesDueJob_WhenOnlyAppDeliveryIsAvailable()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("job-scheduler");
        var agentsRoot = Path.Combine(Path.GetTempPath(), $"openparrot-job-agents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(agentsRoot, "jarvis"));

        var currentMinute = TruncateToMinute(DateTimeOffset.UtcNow);
        var previousMinute = currentMinute.AddMinutes(-1);

        await File.WriteAllTextAsync(Path.Combine(agentsRoot, "jarvis", "agent.json"), JsonSerializer.Serialize(new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow)));

        await File.WriteAllTextAsync(Path.Combine(agentsRoot, "jarvis", "JOBS.md"), """
---
jobs:
  - id: daily-briefing
    name: Daily Briefing
    description: Sends the daily morning briefing.
    schedule: "* * * * *"
    message: "Gib mir ein Morning Briefing"
    enabled: true
---
""");

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:RouteConnectionString"] = databaseConnection,
                ["OpenParrot:Agents:ConfigRoot"] = agentsRoot,
                ["OpenParrot:Jobs:Scheduler:PollIntervalSeconds"] = "1",
                ["OpenParrot:Security:InternalApiKey"] = "unit-test-internal-api-key-6c8a1e4f9b2d7530",
                ["OpenParrot:SettingsBaseUrl"] = "http://openparrot-settings"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();
        services.AddScoped<ScheduledJobStateStore>();

        await using (var setupProvider = services.BuildServiceProvider())
        {
            using var scope = setupProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            var stateStore = scope.ServiceProvider.GetRequiredService<ScheduledJobStateStore>();
            await stateStore.UpsertAsync("jarvis", "daily-briefing", previousMinute, previousMinute, CancellationToken.None);
        }

        var httpFactory = new StubHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/jobs")
            {
                return JsonResponse<IReadOnlyList<SettingsJobRecord>>([
                    new SettingsJobRecord(
                        AgentId: "jarvis",
                        JobId: "daily-briefing",
                        Name: "Daily Briefing",
                        Description: "Sends the daily morning briefing.",
                        Schedule: "* * * * *",
                        Message: "Gib mir ein Morning Briefing",
                        Enabled: true,
                        TimeZone: null,
                        UpdatedAt: DateTimeOffset.UtcNow,
                        CreatorUserId: "user-123")
                ]);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });
        var settingsClient = new RouteSettingsClient(config, httpFactory, NullLogger<RouteSettingsClient>.Instance);
        var registry = new SettingsBackedJobRegistry(settingsClient);

        await using var provider = services.BuildServiceProvider();
        var scheduler = new JobSchedulerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            config,
            registry,
            NullLogger<JobSchedulerService>.Instance);

        await scheduler.StartAsync(CancellationToken.None);
        await WaitUntilAsync(async () =>
        {
            await using var assertionProvider = services.BuildServiceProvider();
            using var scope = assertionProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            return await db.QueueItems.AnyAsync();
        }, TimeSpan.FromSeconds(5));
        await scheduler.StopAsync(CancellationToken.None);

        await using (var assertionProvider = services.BuildServiceProvider())
        {
            using var scope = assertionProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            var queueItems = await db.QueueItems.ToListAsync();
            var queued = Assert.Single(queueItems);
            Assert.Equal("jarvis", queued.AgentId);
            Assert.Equal("daily-briefing", queued.JobId);
            Assert.Equal((int)ChannelKind.Schedule, queued.Channel);
            Assert.Equal("user-123", queued.UserId);
        }

        Directory.Delete(agentsRoot, recursive: true);
    }

    private static DateTimeOffset TruncateToMinute(DateTimeOffset value)
        => new(value.Year, value.Month, value.Day, value.Hour, value.Minute, 0, value.Offset);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("Condition not met within timeout.");
    }

    private static HttpResponseMessage JsonResponse<T>(T payload)
    {
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
    }

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHttpMessageHandler(responseFactory), disposeHandler: true);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responseFactory(request));
        }
    }
}
