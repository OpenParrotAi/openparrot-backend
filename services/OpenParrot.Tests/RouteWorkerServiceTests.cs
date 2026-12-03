using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class RouteWorkerServiceTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_ProcessesQueuedRequest_ThroughOrchestrator(bool auditFails)
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-worker");

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();

        await using (var setupProvider = services.BuildServiceProvider())
        {
            using var setupScope = setupProvider.CreateScope();
            var db = setupScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            var queue = setupScope.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest("jarvis", "123", "hello", ChannelKind.Telegram, DateTimeOffset.UtcNow), CancellationToken.None);
        }

        var handler = new RecordingHttpMessageHandler(forceAuditFailure: auditFails);
        var httpFactory = new StubHttpClientFactory(new HttpClient(handler));
        var config = BuildWorkerConfig(new Dictionary<string, string?>
        {
            ["OpenParrot:RouteConnectionString"] = databaseConnection,
            ["OpenParrot:RouteWorker:MaxRetries"] = "1",
            ["OpenParrot:RouteWorker:RetryDelayMs"] = "0"
        });

        var orchestrator = new StubAgentRunOrchestrator();

        await using var provider = services.BuildServiceProvider();
        var worker = new RouteWorkerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpFactory,
            config,
            new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance),
            orchestrator,
            NullLogger<RouteWorkerService>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(async () =>
        {
            await using var scopeProvider = services.BuildServiceProvider();
            using var scope = scopeProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            return !await db.QueueItems.AnyAsync();
        }, TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, orchestrator.CallCount);
        Assert.Contains(handler.Requests, x => x.Path.Contains("/api/audit/events", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Worker_AcknowledgementDatabaseFailure_ReconcilesWithoutRestartOrReplay()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("route-worker-ack-failure");
        var fault = new RejectAcknowledgementInterceptor();
        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(o => o.UseNpgsql(connection).AddInterceptors(fault));
        services.AddScoped<RouteQueue>();
        services.AddSingleton<RouteExecutionContext>();
        await using var provider = services.BuildServiceProvider();
        using (var setup = provider.CreateScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            var queue = setup.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest("jarvis", "u-1", "first", ChannelKind.App,
                DateTimeOffset.UtcNow, ChatSessionId: "chat-1"), CancellationToken.None);
            await queue.EnqueueAsync(new AgentRequest("jarvis", "u-1", "second", ChannelKind.App,
                DateTimeOffset.UtcNow, ChatSessionId: "chat-2"), CancellationToken.None);
        }
        var execution = provider.GetRequiredService<RouteExecutionContext>();
        using var handler = new RecordingHttpMessageHandler();
        using var httpClient = new HttpClient(handler);
        var factory = new StubHttpClientFactory(httpClient);
        var config = BuildWorkerConfig();
        var orchestrator = new StubAgentRunOrchestrator();
        using var worker = new RouteWorkerService(provider.GetRequiredService<IServiceScopeFactory>(), factory, config,
            new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance), orchestrator,
            NullLogger<RouteWorkerService>.Instance, executionContext: execution);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Task.FromResult(execution.HasPendingReconciliation), TimeSpan.FromSeconds(10));
            Assert.Equal(1, orchestrator.CallCount);
            using (var verification = provider.CreateScope())
            {
                var db = verification.ServiceProvider.GetRequiredService<RouteDbContext>();
                var claim = await db.QueueItems.SingleAsync(x => x.Message == "first");
                Assert.Equal(execution.ProcessGeneration, claim.ProcessGeneration);
                Assert.True(claim.ExecutionCompleted);
                Assert.Single(await db.ChatActivities.ToListAsync());
                Assert.Null((await db.QueueItems.SingleAsync(x => x.Message == "second")).ProcessGeneration);
            }
        }
        finally { await worker.StopAsync(CancellationToken.None); }

        fault.Reject = false;
        var recovery = new RouteClaimRecoveryService(provider.GetRequiredService<IServiceScopeFactory>(), factory,
            config, execution, NullLogger<RouteClaimRecoveryService>.Instance);
        Assert.True(await recovery.RecoverOneAsync(CancellationToken.None));
        Assert.False(execution.HasPendingReconciliation);
        using var finalScope = provider.CreateScope();
        var final = finalScope.ServiceProvider.GetRequiredService<RouteDbContext>();
        Assert.Equal("second", (await final.QueueItems.SingleAsync()).Message);
        Assert.Empty(await final.ChatActivities.ToListAsync());
        Assert.Empty(await final.DeadLetters.ToListAsync());
        Assert.Equal(1, orchestrator.CallCount);
    }

    [Fact]
    public async Task Worker_TaskReconciliation500_RetainsClaimWithoutReplay()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("route-worker-task-outage");
        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(connection));
        services.AddScoped<RouteQueue>();
        await using var provider = services.BuildServiceProvider();
        using (var setup = provider.CreateScope())
        {
            await setup.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            await setup.ServiceProvider.GetRequiredService<RouteQueue>().EnqueueAsync(new AgentRequest(
                "jarvis", "u-1", "fail", ChannelKind.App, DateTimeOffset.UtcNow,
                CorrelationId: "task-outage", ChatSessionId: "chat-outage", SuppressUserVisibleOutput: true), CancellationToken.None);
        }
        var handler = new RecordingHttpMessageHandler(forceTaskFailure: true);
        var config = BuildWorkerConfig(new() { ["OpenParrot:RouteWorker:MaxRetries"] = "0" });
        var orchestrator = new ThrowingAgentRunOrchestrator(LlmProviderFailureKind.Request);
        var worker = new RouteWorkerService(provider.GetRequiredService<IServiceScopeFactory>(),
            new StubHttpClientFactory(new HttpClient(handler)), config,
            new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance),
            orchestrator, NullLogger<RouteWorkerService>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(async () =>
            {
                using var scope = provider.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<RouteDbContext>().QueueItems
                    .AnyAsync(x => x.ProcessGeneration == "reconciliation-pending");
            }, TimeSpan.FromSeconds(5));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
        using var assertion = provider.CreateScope();
        var db = assertion.ServiceProvider.GetRequiredService<RouteDbContext>();
        Assert.Single(await db.QueueItems.ToListAsync());
        Assert.Single(await db.ChatActivities.ToListAsync());
        Assert.Single(await db.DeadLetters.ToListAsync());
        Assert.Equal(1, orchestrator.CallCount);
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData(LlmProviderFailureKind.Availability, 2)]
    [InlineData(LlmProviderFailureKind.Request, 1)]
    [InlineData(LlmProviderFailureKind.Configuration, 1)]
    public async Task Worker_MovesToDeadLetter_WithoutRetryingPermanentProviderFailures(
        LlmProviderFailureKind? failureKind, int expectedAttempts)
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-worker");

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();

        await using (var setupProvider = services.BuildServiceProvider())
        {
            using var setupScope = setupProvider.CreateScope();
            var db = setupScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            var queue = setupScope.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest(
                "jarvis",
                "u-1",
                "fail",
                ChannelKind.App,
                DateTimeOffset.UtcNow,
                CorrelationId: "delegation-deadletter"), CancellationToken.None);
        }

        var handler = new RecordingHttpMessageHandler();
        var httpFactory = new StubHttpClientFactory(new HttpClient(handler));
        var config = BuildWorkerConfig(new Dictionary<string, string?>
        {
            ["OpenParrot:RouteConnectionString"] = databaseConnection,
            ["OpenParrot:RouteWorker:MaxRetries"] = "1",
            ["OpenParrot:RouteWorker:RetryDelayMs"] = "0"
        });

        await using var provider = services.BuildServiceProvider();
        var standaloneCoordinator = new RecordingStandaloneDelegationCoordinator();
        var runCompletedNotifier = new RecordingRunCompletedNotifier();
        var orchestrator = new ThrowingAgentRunOrchestrator(failureKind);
        var worker = new RouteWorkerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpFactory,
            config,
            new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance),
            orchestrator,
            NullLogger<RouteWorkerService>.Instance,
            standaloneDelegationCoordinator: standaloneCoordinator,
            runCompletedNotifier: runCompletedNotifier);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(async () =>
        {
            await using var assertionProvider = services.BuildServiceProvider();
            using var scope = assertionProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            return await db.DeadLetters.AnyAsync();
        }, TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        await using (var assertionProvider = services.BuildServiceProvider())
        {
            using var scope = assertionProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            var dead = await db.DeadLetters.SingleAsync();
            Assert.Equal("jarvis", dead.AgentId);
            Assert.Equal(expectedAttempts, dead.AttemptCount);
            Assert.False(dead.PersistRequestMessageToSession);
        }
        Assert.Equal("delegation-deadletter", standaloneCoordinator.DelegationId);
        Assert.Contains("orchestrator failure", standaloneCoordinator.FailureReason, StringComparison.Ordinal);
        Assert.Equal(1, standaloneCoordinator.TerminalFailureCount);
        Assert.Equal(expectedAttempts, orchestrator.CallCount);
        var notification = Assert.Single(runCompletedNotifier.Notifications);
        Assert.Equal(RunStatus.DeadLettered, notification.Status);
        Assert.Equal("delegation-deadletter", notification.CorrelationId);
        Assert.Contains("orchestrator failure", notification.FailureReason, StringComparison.Ordinal);

        var failureMessage = Assert.Single(handler.Requests, request =>
            request.Path == "/api/sessions/jarvis/messages"
            && request.Method == HttpMethod.Post);
        Assert.Contains($"failed-run-{expectedAttempts}", failureMessage.Body, StringComparison.Ordinal);
        Assert.Contains(
            failureKind is LlmProviderFailureKind.Request
                ? "model provider rejected the request"
                : failureKind is LlmProviderFailureKind.Configuration
                    ? "model provider configuration is invalid"
                    : failureKind is LlmProviderFailureKind.Availability
                        ? "model provider was unavailable"
                        : "Something went wrong",
            failureMessage.Body,
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Worker_RetriesAttemptFailure_WithoutPrematureDelegationFailure(bool inputPersisted)
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-worker");
        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();

        await using (var setupProvider = services.BuildServiceProvider())
        {
            using var setupScope = setupProvider.CreateScope();
            await setupScope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            await setupScope.ServiceProvider.GetRequiredService<RouteQueue>().EnqueueAsync(
                new AgentRequest(
                    "scribe",
                    "u-1",
                    "retry delegated work",
                    ChannelKind.App,
                    DateTimeOffset.UtcNow,
                    CorrelationId: "delegation-retry"),
                CancellationToken.None);
        }

        var config = BuildWorkerConfig(new Dictionary<string, string?>
        {
            ["OpenParrot:RouteConnectionString"] = databaseConnection,
            ["OpenParrot:RouteWorker:MaxRetries"] = "1",
            ["OpenParrot:RouteWorker:RetryDelayMs"] = "0"
        });
        var coordinator = new RecordingStandaloneDelegationCoordinator();
        var notifier = new RecordingRunCompletedNotifier();
        var orchestrator = new FailOnceAgentRunOrchestrator(inputPersisted);
        await using var provider = services.BuildServiceProvider();
        var worker = new RouteWorkerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StubHttpClientFactory(new HttpClient(new RecordingHttpMessageHandler())),
            config,
            new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance),
            orchestrator,
            NullLogger<RouteWorkerService>.Instance,
            standaloneDelegationCoordinator: coordinator,
            runCompletedNotifier: notifier);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => Task.FromResult(orchestrator.CallCount >= 2), TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        using (var assertionScope = provider.CreateScope())
        {
            var db = assertionScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Empty(await db.QueueItems.AsNoTracking().ToListAsync());
            Assert.Empty(await db.DeadLetters.AsNoTracking().ToListAsync());
        }
        Assert.Equal(0, coordinator.TerminalFailureCount);
        Assert.Empty(notifier.Notifications);
        Assert.Equal(new[] { true, !inputPersisted }, orchestrator.PersistInputFlags);
    }

    [Fact]
    public async Task ListDeadLetters_ReturnsRows()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-worker");

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        await db.Database.MigrateAsync();

        db.DeadLetters.Add(new DeadLetterItem
        {
            AgentId = "jarvis",
            UserId = "u-1",
            Message = "first",
            Channel = (int)ChannelKind.App,
            AttemptCount = 1,
            LastError = "boom-1",
            RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            FailedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        db.DeadLetters.Add(new DeadLetterItem
        {
            AgentId = "jarvis",
            UserId = "u-2",
            Message = "second",
            Channel = (int)ChannelKind.App,
            AttemptCount = 2,
            LastError = "boom-2",
            RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            FailedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
        var rows = await queue.ListDeadLettersAsync("jarvis", 20, CancellationToken.None);

        Assert.Equal(2, rows.Count);
        Assert.Equal("second", rows[0].Message);
        Assert.Equal("first", rows[1].Message);
    }

    [Fact]
    public async Task Worker_ProcessesQueuedRun_ThroughOrchestrator()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-worker");

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();

        await using (var setupProvider = services.BuildServiceProvider())
        {
            using var setupScope = setupProvider.CreateScope();
            var db = setupScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            var queue = setupScope.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest("jarvis", "u-1", "hello", ChannelKind.App, DateTimeOffset.UtcNow), CancellationToken.None);
        }

        var handler = new RecordingHttpMessageHandler();
        var httpFactory = new StubHttpClientFactory(new HttpClient(handler));
        var config = BuildWorkerConfig(new Dictionary<string, string?>
        {
            ["OpenParrot:RouteConnectionString"] = databaseConnection,
            ["OpenParrot:RouteWorker:MaxRetries"] = "1",
            ["OpenParrot:RouteWorker:RetryDelayMs"] = "0"
        });

        var orchestrator = new StubAgentRunOrchestrator();

        await using var provider = services.BuildServiceProvider();
        var worker = new RouteWorkerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpFactory,
            config,
            new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance),
            orchestrator,
            NullLogger<RouteWorkerService>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(async () =>
        {
            await using var scopeProvider = services.BuildServiceProvider();
            using var scope = scopeProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            return !await db.QueueItems.AnyAsync();
        }, TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, orchestrator.CallCount);
        Assert.Contains(handler.Requests, x => x.Path.Contains("/api/audit/events", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StopAsync_DrainsInFlightRun_BeforeWorkerExits()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-worker");

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();

        await using (var setupProvider = services.BuildServiceProvider())
        {
            using var setupScope = setupProvider.CreateScope();
            var db = setupScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            var queue = setupScope.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest("jarvis", "u-1", "drain", ChannelKind.App, DateTimeOffset.UtcNow), CancellationToken.None);
        }

        var handler = new RecordingHttpMessageHandler();
        var httpFactory = new StubHttpClientFactory(new HttpClient(handler));
        var config = BuildWorkerConfig(new Dictionary<string, string?>
        {
            ["OpenParrot:RouteConnectionString"] = databaseConnection,
            ["OpenParrot:RouteWorker:MaxRetries"] = "1",
            ["OpenParrot:RouteWorker:RetryDelayMs"] = "0",
            ["OpenParrot:RouteWorker:ShutdownDrainTimeoutSeconds"] = "5"
        });

        var orchestrator = new BlockingAgentRunOrchestrator();

        await using var provider = services.BuildServiceProvider();
        var worker = new RouteWorkerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpFactory,
            config,
            new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance),
            orchestrator,
            NullLogger<RouteWorkerService>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopTask = worker.StopAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.False(stopTask.IsCompleted);

        orchestrator.AllowCompletion.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, orchestrator.CallCount);

        await using (var assertionProvider = services.BuildServiceProvider())
        {
            using var scope = assertionProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.False(await db.QueueItems.AnyAsync());
        }
    }

    [Fact]
    public async Task StopAsync_CancelsInFlightRun_WhenShutdownDrainTimeoutExpires()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-worker");

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();

        await using (var setupProvider = services.BuildServiceProvider())
        {
            using var setupScope = setupProvider.CreateScope();
            var db = setupScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            var queue = setupScope.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest("jarvis", "u-1", "cancel", ChannelKind.App, DateTimeOffset.UtcNow), CancellationToken.None);
        }

        var handler = new RecordingHttpMessageHandler();
        var httpFactory = new StubHttpClientFactory(new HttpClient(handler));
        var config = BuildWorkerConfig(new Dictionary<string, string?>
        {
            ["OpenParrot:RouteConnectionString"] = databaseConnection,
            ["OpenParrot:RouteWorker:MaxRetries"] = "1",
            ["OpenParrot:RouteWorker:RetryDelayMs"] = "0",
            ["OpenParrot:RouteWorker:ShutdownDrainTimeoutSeconds"] = "1"
        });

        var orchestrator = new CancellationAwareBlockingAgentRunOrchestrator();

        await using var provider = services.BuildServiceProvider();
        var worker = new RouteWorkerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpFactory,
            config,
            new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance),
            orchestrator,
            NullLogger<RouteWorkerService>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await worker.StopAsync(CancellationToken.None);

        await orchestrator.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, orchestrator.CallCount);
    }

    [Fact]
    public async Task RouteQueue_RoundTripsAttachments_AndPreservesDeadLetters()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-worker");

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        await db.Database.MigrateAsync();
        var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();

        var request = new AgentRequest(
            "jarvis",
            "u-1",
            string.Empty,
            ChannelKind.App,
            DateTimeOffset.UtcNow,
            Attachments:
            [
                new MessageAttachment("att-1", AttachmentKind.Image, "image/png", null, "diagram.png", 5, "/tmp/diagram.png")
            ],
            SuppressUserVisibleOutput: true,
            PersistRequestMessageToSession: false,
            WorkflowPlanId: "plan-queue",
            WorkflowNodeId: "node-a",
            DelegationOwnerAgentId: "root-owner");

        await queue.EnqueueAsync(request, CancellationToken.None);
        var workItem = await queue.DequeueNextAnyAsync(CancellationToken.None);

        Assert.NotNull(workItem);
        Assert.True(workItem!.Request.SuppressUserVisibleOutput);
        Assert.False(workItem.Request.PersistRequestMessageToSession);
        Assert.Equal("root-owner", workItem.Request.DelegationOwnerAgentId);
        Assert.Equal("plan-queue", workItem.Request.WorkflowArtifactPlanId);
        Assert.Equal("node-a", workItem.Request.WorkflowArtifactNodeId);
        var attachment = Assert.Single(workItem!.Request.Attachments!);
        Assert.Equal("att-1", attachment.AttachmentId);
        Assert.Equal("/tmp/diagram.png", attachment.StoragePath);

        await queue.RequeueAsync(workItem, CancellationToken.None);
        var retried = await queue.DequeueNextAnyAsync(CancellationToken.None);
        Assert.NotNull(retried);
        Assert.Equal("root-owner", retried!.Request.DelegationOwnerAgentId);
        Assert.Equal("plan-queue", retried.Request.WorkflowArtifactPlanId);
        Assert.Equal("node-a", retried.Request.WorkflowArtifactNodeId);

        await queue.MoveToDeadLetterAsync(retried, "boom", CancellationToken.None);
        var deadLetter = await db.DeadLetters.SingleAsync();
        Assert.True(deadLetter.SuppressUserVisibleOutput);
        Assert.False(deadLetter.PersistRequestMessageToSession);
        Assert.Equal("root-owner", deadLetter.DelegationOwnerAgentId);
        Assert.Equal("plan-queue", deadLetter.WorkflowArtifactPlanId);
        Assert.Equal("node-a", deadLetter.WorkflowArtifactNodeId);
        Assert.Contains("att-1", deadLetter.AttachmentsJson!, StringComparison.Ordinal);

        var replay = await queue.ReplayDeadLetterAsync(deadLetter.Id, CancellationToken.None);
        Assert.NotNull(replay);
        var replayed = await queue.DequeueNextAnyAsync(CancellationToken.None);
        Assert.NotNull(replayed);
        Assert.True(replayed!.Request.SuppressUserVisibleOutput);
        Assert.False(replayed.Request.PersistRequestMessageToSession);
        Assert.Equal("root-owner", replayed.Request.DelegationOwnerAgentId);
        Assert.Equal("plan-queue", replayed.Request.WorkflowArtifactPlanId);
        Assert.Equal("node-a", replayed.Request.WorkflowArtifactNodeId);
    }

    private static IConfiguration BuildWorkerConfig(Dictionary<string, string?>? overrides = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["OpenParrot:SessionBaseUrl"] = "http://session",
            ["OpenParrot:ConnectBaseUrl"] = "http://connect",
            ["OpenParrot:Security:InternalApiKey"] = "unit-test-internal-api-key-6c8a1e4f9b2d7530"
        };

        if (overrides is not null)
        {
            foreach (var pair in overrides)
            {
                values[pair.Key] = pair.Value;
            }
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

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

    private sealed class RejectAcknowledgementInterceptor : DbCommandInterceptor
    {
        public bool Reject { get; set; } = true;
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Reject && command.CommandText.StartsWith("DELETE FROM \"RouteQueueItems\"", StringComparison.Ordinal))
                throw new InvalidOperationException("Database rejected acknowledgement.");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name = "") => client;
    }

    private sealed class StubAgentRunOrchestrator : IAgentRunOrchestrator
    {
        public int CallCount { get; private set; }

        public Task<AgentRunOutcome> ExecuteAsync(AgentRequest request, AgentRuntimeConfig agentConfig, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new AgentRunOutcome(Guid.NewGuid().ToString("N"), "worker response", RunStatus.Completed));
        }
    }

    private sealed class ThrowingAgentRunOrchestrator(LlmProviderFailureKind? failureKind) : IAgentRunOrchestrator
    {
        public int CallCount { get; private set; }

        public Task<AgentRunOutcome> ExecuteAsync(AgentRequest request, AgentRuntimeConfig agentConfig, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new AgentRunAttemptFailedException(
                $"failed-run-{CallCount}",
                "orchestrator failure",
                failureKind is { } kind
                    ? new LlmProviderCallException(LlmProviderKind.Gemini, "gemini-test", kind, "orchestrator failure")
                    : new InvalidOperationException("orchestrator failure"),
                requestMessagePersisted: true);
        }
    }

    private sealed class FailOnceAgentRunOrchestrator(bool inputPersisted) : IAgentRunOrchestrator
    {
        public int CallCount { get; private set; }
        public List<bool> PersistInputFlags { get; } = [];

        public Task<AgentRunOutcome> ExecuteAsync(AgentRequest request, AgentRuntimeConfig agentConfig, CancellationToken cancellationToken)
        {
            CallCount++;
            PersistInputFlags.Add(request.PersistRequestMessageToSession);
            if (CallCount == 1)
            {
                throw new AgentRunAttemptFailedException(
                    "failed-run-1",
                    "provider timeout",
                    new TimeoutException("provider timeout"), inputPersisted);
            }

            return Task.FromResult(new AgentRunOutcome("successful-run-2", "completed after retry", RunStatus.Completed));
        }
    }

    private sealed class BlockingAgentRunOrchestrator : IAgentRunOrchestrator
    {
        public int CallCount { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AgentRunOutcome> ExecuteAsync(AgentRequest request, AgentRuntimeConfig agentConfig, CancellationToken cancellationToken)
        {
            CallCount++;
            Started.TrySetResult();
            await AllowCompletion.Task.WaitAsync(cancellationToken);
            return new AgentRunOutcome(Guid.NewGuid().ToString("N"), "drained", RunStatus.Completed);
        }
    }

    private sealed class CancellationAwareBlockingAgentRunOrchestrator : IAgentRunOrchestrator
    {
        public int CallCount { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AgentRunOutcome> ExecuteAsync(AgentRequest request, AgentRuntimeConfig agentConfig, CancellationToken cancellationToken)
        {
            CallCount++;
            Started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                return new AgentRunOutcome(Guid.NewGuid().ToString("N"), string.Empty, RunStatus.Failed, "Route worker shutdown interrupted the run before completion.");
            }

            throw new InvalidOperationException("Expected cancellation before completion.");
        }
    }

    private sealed class RecordingStandaloneDelegationCoordinator : IStandaloneDelegationCoordinator
    {
        public string? DelegationId { get; private set; }
        public string? FailureReason { get; private set; }
        public int TerminalFailureCount { get; private set; }

        public Task<StandaloneDelegationWaitResolution> ResolveWaitAsync(
            string delegationId,
            AgentDelegationStatusDocument observedStatus,
            CancellationToken cancellationToken)
            => Task.FromResult(new StandaloneDelegationWaitResolution(false, observedStatus));

        public Task RecordTerminalFailureAsync(
            string? delegationId,
            string failureReason,
            CancellationToken cancellationToken)
        {
            DelegationId = delegationId;
            FailureReason = failureReason;
            TerminalFailureCount++;
            return Task.CompletedTask;
        }

        public Task<int> CancelForPlanAsync(string planId, CancellationToken cancellationToken)
            => Task.FromResult(0);
    }

    private sealed class RecordingRunCompletedNotifier : IRunCompletedNotifier
    {
        public List<RunCompletedNotification> Notifications { get; } = [];

        public void Publish(RunCompletedNotification notification)
            => Notifications.Add(notification);

        public IDisposable Subscribe(Func<RunCompletedNotification, CancellationToken, Task> handler)
            => new NoopDisposable();

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class RecordingHttpMessageHandler(bool forceSessionFailure = false, bool forceAuditFailure = false, bool forceTaskFailure = false) : HttpMessageHandler
    {
        public List<(string Path, HttpMethod Method, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((path, request.Method, body));

            if (forceAuditFailure && path == "/api/audit/events") throw new HttpRequestException("Audit unavailable after completed run.");

            if (forceTaskFailure && path.StartsWith("/api/tasks/by-correlation/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            if (forceSessionFailure && path.Contains("/api/sessions/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = JsonContent.Create(new { error = "session down" })
                };
            }

            return await Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { ok = true })
            });
        }
    }
}
