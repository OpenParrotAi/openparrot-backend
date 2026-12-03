using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Attachments;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class RetentionCleanupServiceTests(PostgresFixture postgres)
{
    [Fact]
    public async Task SessionRetentionCleanup_PreservesMessages_AndDeletesExpiredTechnicalRows()
    {
        var now = DateTimeOffset.UtcNow;
        var attachmentRoot = Path.Combine(Path.GetTempPath(), $"openparrot-attachments-retention-test-{Guid.NewGuid():N}");
        var sessionDatabaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-retention");
        var routeDatabaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-retention");
        string recentRunId;
        string activeRunId;
        Directory.CreateDirectory(attachmentRoot);
        var expiredAttachmentPath = CreateAttachmentFile(attachmentRoot, "jarvis/20240101/expired.bin", now.AddDays(-8));
        var sharedAttachmentPath = CreateAttachmentFile(attachmentRoot, "jarvis/20240101/shared.bin", now.AddDays(-8));
        var recentAttachmentPath = CreateAttachmentFile(attachmentRoot, "jarvis/20240101/recent.bin", now.AddDays(-8));
        var orphanAttachmentPath = CreateAttachmentFile(attachmentRoot, "jarvis/20240101/orphan.bin", now.AddDays(-8));

        var services = new ServiceCollection();
        services.AddDbContext<SessionDbContext>(options => options.UseNpgsql(sessionDatabaseConnection));
        services.AddScoped<SessionStore>();
        services.AddSingleton<AttachmentRetentionPruner>();

        var routeServices = new ServiceCollection();
        routeServices.AddDbContext<RouteDbContext>(options => options.UseNpgsql(routeDatabaseConnection));
        routeServices.AddScoped<RouteQueue>();

        await using var provider = services.BuildServiceProvider();
        await using var routeProvider = routeServices.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SessionDbContext>();
            await db.Database.MigrateAsync();

            var store = scope.ServiceProvider.GetRequiredService<SessionStore>();
            var expiredRun = await store.AddRunAsync(new Run(
                RunId: string.Empty,
                AgentId: "jarvis",
                UserId: "u-1",
                Channel: ChannelKind.App,
                Status: RunStatus.Completed,
                CreatedAt: now.AddDays(-9),
                StartedAt: now.AddDays(-9),
                CompletedAt: now.AddDays(-8)), CancellationToken.None);

            var recentRun = await store.AddRunAsync(new Run(
                RunId: string.Empty,
                AgentId: "jarvis",
                UserId: "u-1",
                Channel: ChannelKind.App,
                Status: RunStatus.Completed,
                CreatedAt: now.AddDays(-2),
                StartedAt: now.AddDays(-2),
                CompletedAt: now.AddDays(-1)), CancellationToken.None);

            var activeRun = await store.AddRunAsync(new Run(
                RunId: string.Empty,
                AgentId: "jarvis",
                UserId: "u-1",
                Channel: ChannelKind.App,
                Status: RunStatus.Running,
                CreatedAt: now.AddDays(-10),
                StartedAt: now.AddDays(-10)), CancellationToken.None);
            recentRunId = recentRun.RunId;
            activeRunId = activeRun.RunId;

            await store.AddRunStepAsync(new RunStep(
                StepId: string.Empty,
                RunId: expiredRun.RunId,
                StepOrder: 1,
                StepType: RunStepType.ModelResponse,
                Status: "completed",
                Name: "expired",
                Input: null,
                Output: "expired",
                StartedAt: now.AddDays(-8),
                CompletedAt: now.AddDays(-8)), CancellationToken.None);

            await store.AddRunStepAsync(new RunStep(
                StepId: string.Empty,
                RunId: recentRun.RunId,
                StepOrder: 1,
                StepType: RunStepType.ModelResponse,
                Status: "completed",
                Name: "recent",
                Input: null,
                Output: "recent",
                StartedAt: now.AddDays(-1),
                CompletedAt: now.AddDays(-1)), CancellationToken.None);

            await store.AddRunStepAsync(new RunStep(
                StepId: string.Empty,
                RunId: activeRun.RunId,
                StepOrder: 1,
                StepType: RunStepType.ModelResponse,
                Status: "running",
                Name: "active",
                Input: null,
                Output: null,
                StartedAt: now.AddDays(-1)), CancellationToken.None);

            await store.AddMessageAsync("jarvis", new SessionMessage(
                MessageId: "msg-expired",
                UserId: "u-1",
                Content: "expired",
                Channel: ChannelKind.App,
                Timestamp: now.AddDays(-8),
                RunId: expiredRun.RunId,
                Role: SessionMessageRole.Assistant,
                Kind: SessionMessageKind.Assistant,
                Attachments:
                [
                    CreateStoredAttachment("att-expired", expiredAttachmentPath),
                    CreateStoredAttachment("att-shared", sharedAttachmentPath)
                ]), CancellationToken.None);

            await store.AddMessageAsync("jarvis", new SessionMessage(
                MessageId: "msg-recent",
                UserId: "u-1",
                Content: "recent",
                Channel: ChannelKind.App,
                Timestamp: now.AddDays(-1),
                RunId: recentRun.RunId,
                Role: SessionMessageRole.Assistant,
                Kind: SessionMessageKind.Assistant,
                Attachments: [CreateStoredAttachment("att-recent", recentAttachmentPath)]), CancellationToken.None);

            await store.AddAuditEventAsync(new AuditEvent(
                EventId: string.Empty,
                Service: "session",
                Scope: "retention",
                Action: "expired",
                AgentId: "jarvis",
                UserId: "u-1",
                Status: "ok",
                Details: "expired",
                Timestamp: now.AddDays(-91)), CancellationToken.None);

            await store.AddAuditEventAsync(new AuditEvent(
                EventId: string.Empty,
                Service: "session",
                Scope: "retention",
                Action: "recent",
                AgentId: "jarvis",
                UserId: "u-1",
                Status: "ok",
                Details: "recent",
                Timestamp: now.AddDays(-1)), CancellationToken.None);
        }

        using (var scope = routeProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();

            var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest(
                "jarvis",
                "u-route",
                "queued",
                ChannelKind.App,
                now.AddDays(-8),
                Attachments: [CreateStoredAttachment("att-route-shared", sharedAttachmentPath)]), CancellationToken.None);
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Retention:RetentionDays"] = "7",
                ["OpenParrot:Attachments:RootPath"] = attachmentRoot,
                ["OpenParrot:SessionConnectionString"] = sessionDatabaseConnection,
                ["OpenParrot:RouteConnectionString"] = routeDatabaseConnection
            })
            .Build();

        var cleanupService = new SessionRetentionCleanupService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            P2PolicyTestValues.SessionPolicy(),
            TimeProvider.System,
            NullLogger<SessionRetentionCleanupService>.Instance);

        var result = await cleanupService.RunCleanupOnceAsync(CancellationToken.None);

        Assert.Equal(0, result.DeletedMessageCount);
        Assert.Equal(1, result.DeletedAuditEventCount);
        Assert.Equal(1, result.DeletedRunCount);
        Assert.Equal(1, result.DeletedRunStepCount);
        Assert.Equal(0, result.DeletedAttachmentFileCount);

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SessionDbContext>();
            Assert.Equal(2, await db.Messages.CountAsync());
            Assert.Single(await db.RunStatistics.ToListAsync());
            Assert.Single(await db.AuditEvents.ToListAsync());
            Assert.Equal(2, await db.Runs.CountAsync());
            Assert.Equal(2, await db.RunSteps.CountAsync());
            Assert.NotNull(await db.Runs.SingleOrDefaultAsync(x => x.RunId == recentRunId));
            Assert.NotNull(await db.Runs.SingleOrDefaultAsync(x => x.RunId == activeRunId));
        }

        Assert.True(File.Exists(expiredAttachmentPath));
        Assert.True(File.Exists(orphanAttachmentPath));
        Assert.True(File.Exists(sharedAttachmentPath));
        Assert.True(File.Exists(recentAttachmentPath));

        Directory.Delete(attachmentRoot, true);
    }

    [Fact]
    public async Task RouteRetentionCleanup_DeletesExpiredDeadLetters_AndKeepsQueueState()
    {
        var now = DateTimeOffset.UtcNow;
        var attachmentRoot = Path.Combine(Path.GetTempPath(), $"openparrot-route-attachments-retention-test-{Guid.NewGuid():N}");
        var routeDatabaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-retention");
        var sessionDatabaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-retention");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-route-workflow-retention-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachmentRoot);
        Directory.CreateDirectory(workspaceRoot);
        var expiredDeadLetterAttachmentPath = CreateAttachmentFile(attachmentRoot, "jarvis/20240101/route-expired.bin", now.AddDays(-8));
        var queueAttachmentPath = CreateAttachmentFile(attachmentRoot, "jarvis/20240101/route-queued.bin", now.AddDays(-8));
        var sharedSessionAttachmentPath = CreateAttachmentFile(attachmentRoot, "jarvis/20240101/route-shared.bin", now.AddDays(-8));
        var orphanAttachmentPath = CreateAttachmentFile(attachmentRoot, "jarvis/20240101/route-orphan.bin", now.AddDays(-8));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Retention:RetentionDays"] = "7",
                ["OpenParrot:Attachments:RootPath"] = attachmentRoot,
                ["OpenParrot:SessionConnectionString"] = sessionDatabaseConnection,
                ["OpenParrot:RouteConnectionString"] = routeDatabaseConnection,
                ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(routeDatabaseConnection));
        services.AddScoped<RouteQueue>();
        services.AddScoped<ScheduledJobStateStore>();
        services.AddSingleton<IWorkspacePathGuard, WorkspacePathGuard>();
        services.AddSingleton<IWorkflowArtifactStore, WorkflowArtifactStore>();

        var sessionServices = new ServiceCollection();
        sessionServices.AddDbContext<SessionDbContext>(options => options.UseNpgsql(sessionDatabaseConnection));
        sessionServices.AddScoped<SessionStore>();

        await using var provider = services.BuildServiceProvider();
        await using var sessionProvider = sessionServices.BuildServiceProvider();
        string expiredArtifactDirectory;
        string activeArtifactDirectory;
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();

            var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest(
                "jarvis",
                "u-1",
                "queued",
                ChannelKind.App,
                now.AddDays(-10),
                Attachments: [CreateStoredAttachment("att-queue", queueAttachmentPath)]), CancellationToken.None);
            await queue.MoveToDeadLetterAsync(
                new RouteWorkItem(
                    QueueItemId: 1,
                    Request: new AgentRequest(
                        "jarvis",
                        "u-1",
                        "expired dead letter",
                        ChannelKind.App,
                        now.AddDays(-10),
                        Attachments: [CreateStoredAttachment("att-dead", expiredDeadLetterAttachmentPath)]),
                    AttemptCount: 1),
                "expired",
                CancellationToken.None);
            await queue.MoveToDeadLetterAsync(
                new RouteWorkItem(
                    QueueItemId: 2,
                    Request: new AgentRequest("jarvis", "u-2", "recent dead letter", ChannelKind.App, now.AddDays(-1)),
                    AttemptCount: 1),
                "recent",
                CancellationToken.None);

            var oldestDeadLetter = await db.DeadLetters.OrderBy(x => x.Id).FirstAsync();
            oldestDeadLetter.FailedAt = now.AddDays(-8);
            var recentDeadLetter = await db.DeadLetters.OrderByDescending(x => x.Id).FirstAsync();
            recentDeadLetter.FailedAt = now.AddDays(-1);
            db.ScheduledJobStates.Add(new ScheduledJobStateEntity
            {
                AgentId = "jarvis",
                JobId = "daily",
                LastScheduledAt = now.AddDays(-8),
                LastEnqueuedAt = now.AddDays(-8),
                UpdatedAt = now.AddDays(-8)
            });
            db.StandaloneDelegations.AddRange(
                new StandaloneDelegationEntity
                {
                    DelegationId = "expired-standalone",
                    SourceAgentId = "jarvis",
                    TargetAgentId = "researcher",
                    OwnerAgentId = "jarvis",
                    UserId = "u-1",
                    SourceRunId = "run-expired",
                    SourceToolCallId = "tool-expired",
                    SourceMessage = "expired",
                    Channel = (int)ChannelKind.App,
                    SourceLoadConversationHistory = true,
                    DeliveryState = nameof(StandaloneDelegationDeliveryState.ResumeQueued),
                    CreatedAt = now.AddDays(-10),
                    DeliveredAt = now.AddDays(-8)
                },
                new StandaloneDelegationEntity
                {
                    DelegationId = "unresolved-standalone",
                    SourceAgentId = "jarvis",
                    TargetAgentId = "researcher",
                    OwnerAgentId = "jarvis",
                    UserId = "u-1",
                    SourceRunId = "run-unresolved",
                    SourceToolCallId = "tool-unresolved",
                    SourceMessage = "unresolved",
                    Channel = (int)ChannelKind.App,
                    SourceLoadConversationHistory = true,
                    DeliveryState = nameof(StandaloneDelegationDeliveryState.ParentSuspended),
                    CreatedAt = now.AddDays(-10),
                    SuspendedAt = now.AddDays(-10)
                });

            var artifactStore = scope.ServiceProvider.GetRequiredService<IWorkflowArtifactStore>();
            var expiredPlan = new DelegationPlanEntity
            {
                PlanId = "expired-plan",
                OwnerAgentId = "jarvis",
                OwnerUserId = "u-1",
                Channel = (int)ChannelKind.App,
                Status = DelegationPlanStatus.Completed.ToString(),
                UserPromptSnapshot = "expired",
                CreatedAt = now.AddDays(-10),
                CompletedAt = now.AddDays(-8)
            };
            var activePlan = new DelegationPlanEntity
            {
                PlanId = "active-plan",
                OwnerAgentId = "jarvis",
                OwnerUserId = "u-1",
                Channel = (int)ChannelKind.App,
                Status = DelegationPlanStatus.Running.ToString(),
                UserPromptSnapshot = "active",
                CreatedAt = now.AddDays(-10)
            };
            db.DelegationPlans.AddRange(expiredPlan, activePlan);
            await db.SaveChangesAsync();
            await artifactStore.EnsurePlanInitializedAsync(expiredPlan, CancellationToken.None);
            await artifactStore.EnsurePlanInitializedAsync(activePlan, CancellationToken.None);
            expiredArtifactDirectory = Path.Combine(workspaceRoot, "data", "route", "workflow-runs", "expired-plan");
            activeArtifactDirectory = Path.Combine(workspaceRoot, "data", "route", "workflow-runs", "active-plan");
            Directory.SetLastWriteTimeUtc(expiredArtifactDirectory, now.AddDays(-8).UtcDateTime);
            Directory.SetLastWriteTimeUtc(activeArtifactDirectory, now.AddDays(-8).UtcDateTime);
        }

        using (var scope = sessionProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SessionDbContext>();
            await db.Database.MigrateAsync();

            var store = scope.ServiceProvider.GetRequiredService<SessionStore>();
            await store.AddMessageAsync("jarvis", new SessionMessage(
                MessageId: "msg-shared",
                UserId: "u-shared",
                Content: "shared",
                Channel: ChannelKind.App,
                Timestamp: now.AddDays(-1),
                Role: SessionMessageRole.User,
                Kind: SessionMessageKind.User,
                Attachments: [CreateStoredAttachment("att-session-shared", sharedSessionAttachmentPath)]), CancellationToken.None);
        }

        var cleanupService = new RouteRetentionCleanupService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            config,
            NullLogger<RouteRetentionCleanupService>.Instance);

        var result = await cleanupService.RunCleanupOnceAsync(CancellationToken.None);

        Assert.Equal(1, result.DeletedDeadLetterCount);
        Assert.Equal(0, result.DeletedAttachmentFileCount);
        Assert.Equal(1, result.DeletedWorkflowRunArtifactDirectoryCount);

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Single(await db.QueueItems.ToListAsync());
            Assert.Single(await db.DeadLetters.ToListAsync());
            Assert.Single(await db.ScheduledJobStates.ToListAsync());
            var retainedDelegation = Assert.Single(await db.StandaloneDelegations.ToListAsync());
            Assert.Equal("unresolved-standalone", retainedDelegation.DelegationId);
        }

        Assert.True(File.Exists(expiredDeadLetterAttachmentPath));
        Assert.True(File.Exists(orphanAttachmentPath));
        Assert.False(Directory.Exists(expiredArtifactDirectory));
        Assert.True(Directory.Exists(activeArtifactDirectory));
        Assert.True(File.Exists(queueAttachmentPath));
        Assert.True(File.Exists(sharedSessionAttachmentPath));

        Directory.Delete(attachmentRoot, true);
        Directory.Delete(workspaceRoot, true);
    }

    private static MessageAttachment CreateStoredAttachment(string attachmentId, string storagePath)
    {
        return new MessageAttachment(attachmentId, AttachmentKind.Binary, "application/octet-stream", StoragePath: storagePath);
    }

    private static string CreateAttachmentFile(string rootPath, string relativePath, DateTimeOffset lastWriteTime)
    {
        var fullPath = Path.Combine(rootPath, relativePath);
        var directoryPath = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            Directory.CreateDirectory(directoryPath);
        }

        File.WriteAllText(fullPath, "payload");
        File.SetLastWriteTimeUtc(fullPath, lastWriteTime.UtcDateTime);
        return fullPath;
    }
}
