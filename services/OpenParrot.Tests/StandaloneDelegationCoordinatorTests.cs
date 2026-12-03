using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class StandaloneDelegationCoordinatorTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Enqueue_PersistsStandaloneTrackingAtomically_WithChildRequest()
    {
        await using var fixture = await CoordinatorFixture.CreateAsync(postgres);
        var child = CreateChildRequest();

        using (var scope = fixture.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RouteQueue>()
                .EnqueueAsync(child, child.CorrelationId, CancellationToken.None);
        }

        using var verificationScope = fixture.Services.CreateScope();
        var db = verificationScope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var queued = Assert.Single(await db.QueueItems.AsNoTracking().Where(x => x.ProcessGeneration == null).ToListAsync());
        var tracked = Assert.Single(await db.StandaloneDelegations.AsNoTracking().ToListAsync());
        Assert.Equal(child.CorrelationId, queued.CorrelationId);
        Assert.Equal("plan-1", queued.WorkflowArtifactPlanId);
        Assert.Equal("node-b", queued.WorkflowArtifactNodeId);
        Assert.Equal(child.CorrelationId, tracked.DelegationId);
        Assert.Equal("jarvis", tracked.SourceAgentId);
        Assert.Equal("scribe", tracked.TargetAgentId);
        Assert.Equal("root-owner", tracked.OwnerAgentId);
        Assert.Equal("outer-correlation", tracked.SourceCorrelationId);
        Assert.Equal("plan-1", tracked.SourceWorkflowPlanId);
        Assert.Equal("node-b", tracked.SourceWorkflowNodeId);
        Assert.Equal("plan-1", tracked.SourceWorkflowArtifactPlanId);
        Assert.Equal("node-b", tracked.SourceWorkflowArtifactNodeId);
        Assert.Equal(StandaloneDelegationDeliveryState.AwaitingInline.ToString(), tracked.DeliveryState);
    }

    [Fact]
    public async Task FastCompletion_IsConsumedInline_WithoutContinuation()
    {
        await using var fixture = await CoordinatorFixture.CreateAsync(postgres);
        var child = CreateChildRequest();
        await fixture.EnqueueAndDequeueChildAsync(child);

        var resolution = await fixture.Coordinator.ResolveWaitAsync(
            child.CorrelationId!,
            CompletedStatus(child.CorrelationId!, "fast result"),
            CancellationToken.None);

        Assert.False(resolution.SuspendParent);
        Assert.Equal("fast result", resolution.Status.FinalText);
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var tracked = Assert.Single(await db.StandaloneDelegations.AsNoTracking().ToListAsync());
        Assert.Equal(StandaloneDelegationDeliveryState.InlineConsumed.ToString(), tracked.DeliveryState);
        Assert.NotNull(tracked.DeliveredAt);
        Assert.Empty(await db.QueueItems.AsNoTracking().Where(x => x.ProcessGeneration == null).ToListAsync());
    }

    [Fact]
    public async Task SlowCompletion_QueuesExactlyOneMetadataPreservingContinuation()
    {
        await using var fixture = await CoordinatorFixture.CreateAsync(postgres);
        var child = CreateChildRequest(sourceSuppressed: true, sourceLoadsHistory: false);
        await fixture.EnqueueAndDequeueChildAsync(child);

        var resolution = await fixture.Coordinator.ResolveWaitAsync(
            child.CorrelationId!,
            QueuedStatus(child.CorrelationId!),
            CancellationToken.None);
        Assert.True(resolution.SuspendParent);

        await fixture.Coordinator.StartAsync(CancellationToken.None);
        fixture.Notifier.Publish(new RunCompletedNotification(
            "child-run-1",
            "scribe",
            child.CorrelationId,
            RunStatus.Completed,
            "delegated result",
            null));

        var continuation = await fixture.WaitForSingleQueuedRequestAsync("jarvis");
        Assert.Equal("outer-correlation", continuation.CorrelationId);
        Assert.Equal("job-1", continuation.JobId);
        Assert.Equal("plan-1", continuation.WorkflowPlanId);
        Assert.Equal("node-b", continuation.WorkflowNodeId);
        Assert.Equal("plan-1", continuation.WorkflowArtifactPlanId);
        Assert.Equal("node-b", continuation.WorkflowArtifactNodeId);
        Assert.Equal("root-owner", continuation.DelegationOwnerAgentId);
        Assert.True(continuation.SuppressUserVisibleOutput);
        Assert.False(continuation.PersistRequestMessageToSession);
        Assert.False(continuation.LoadConversationHistory);
        Assert.Contains("Original parent task", continuation.Message, StringComparison.Ordinal);
        Assert.Contains("delegated result", continuation.Message, StringComparison.Ordinal);

        fixture.Notifier.Publish(new RunCompletedNotification(
            "child-run-1",
            "scribe",
            child.CorrelationId,
            RunStatus.Completed,
            "delegated result",
            null));
        await Task.Delay(150);
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        Assert.Empty(await db.QueueItems.AsNoTracking().Where(x => x.ProcessGeneration == null).ToListAsync());
        var tracked = Assert.Single(await db.StandaloneDelegations.AsNoTracking().ToListAsync());
        Assert.Equal(StandaloneDelegationDeliveryState.ResumeQueued.ToString(), tracked.DeliveryState);
        Assert.NotNull(tracked.ResumeRequestId);
        Assert.NotNull(tracked.DeliveredAt);
    }

    [Fact]
    public async Task RestartReconcile_QueuesContinuation_ForCompletedSuspendedChild()
    {
        var statusResolver = new MutableStatusResolver();
        await using var fixture = await CoordinatorFixture.CreateAsync(postgres, statusResolver);
        var child = CreateChildRequest();
        await fixture.EnqueueAndDequeueChildAsync(child);

        var resolution = await fixture.Coordinator.ResolveWaitAsync(
            child.CorrelationId!,
            QueuedStatus(child.CorrelationId!),
            CancellationToken.None);
        Assert.True(resolution.SuspendParent);

        statusResolver.Status = CompletedStatus(child.CorrelationId!, "reconciled result");
        await fixture.Coordinator.StartAsync(CancellationToken.None);

        var continuation = await fixture.WaitForSingleQueuedRequestAsync("jarvis");
        Assert.Contains("reconciled result", continuation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reconcile_DoesNotConsumeRetryableAttemptFailure_BeforeDeadLetter()
    {
        var statusResolver = new MutableStatusResolver();
        await using var fixture = await CoordinatorFixture.CreateAsync(postgres, statusResolver);
        var child = CreateChildRequest();
        await fixture.EnqueueAndDequeueChildAsync(child);
        Assert.True((await fixture.Coordinator.ResolveWaitAsync(
            child.CorrelationId!,
            QueuedStatus(child.CorrelationId!),
            CancellationToken.None)).SuspendParent);
        statusResolver.Status = FailedStatus(
            child.CorrelationId!,
            AgentRunAttemptFailedException.PersistedFailurePrefix + "provider timeout");

        await fixture.Coordinator.StartAsync(CancellationToken.None);
        await Task.Delay(150);

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        Assert.Empty(await db.QueueItems.AsNoTracking().Where(x => x.ProcessGeneration == null).ToListAsync());
        var tracked = Assert.Single(await db.StandaloneDelegations.AsNoTracking().ToListAsync());
        Assert.Equal(StandaloneDelegationDeliveryState.ParentSuspended.ToString(), tracked.DeliveryState);
        Assert.Equal("queued", tracked.ChildStatus);
    }

    [Fact]
    public async Task Reconcile_ConsumesRetryableAttemptFailure_AfterDeadLetter()
    {
        var statusResolver = new MutableStatusResolver();
        await using var fixture = await CoordinatorFixture.CreateAsync(postgres, statusResolver);
        var child = CreateChildRequest();
        await fixture.EnqueueAndDequeueChildAsync(child);
        Assert.True((await fixture.Coordinator.ResolveWaitAsync(
            child.CorrelationId!,
            QueuedStatus(child.CorrelationId!),
            CancellationToken.None)).SuspendParent);
        statusResolver.Status = FailedStatus(
            child.CorrelationId!,
            AgentRunAttemptFailedException.PersistedFailurePrefix + "provider timeout");
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            db.DeadLetters.Add(new DeadLetterItem
            {
                AgentId = child.AgentId,
                UserId = child.UserId,
                CorrelationId = child.CorrelationId,
                Message = child.Message,
                Channel = (int)child.Channel,
                SuppressUserVisibleOutput = true,
                PersistRequestMessageToSession = true,
                LoadConversationHistory = false,
                AttemptCount = 4,
                LastError = "provider timeout after retries",
                RequestedAt = child.RequestedAt,
                FailedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await fixture.Coordinator.StartAsync(CancellationToken.None);

        var continuation = await fixture.WaitForSingleQueuedRequestAsync("jarvis");
        Assert.Contains("provider timeout after retries", continuation.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(AgentRunAttemptFailedException.PersistedFailurePrefix, continuation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TerminalWorkerFailure_ResumesParentWithExplicitFailureContext()
    {
        await using var fixture = await CoordinatorFixture.CreateAsync(postgres);
        var child = CreateChildRequest();
        await fixture.EnqueueAndDequeueChildAsync(child);
        Assert.True((await fixture.Coordinator.ResolveWaitAsync(
            child.CorrelationId!,
            QueuedStatus(child.CorrelationId!),
            CancellationToken.None)).SuspendParent);

        await fixture.Coordinator.RecordTerminalFailureAsync(
            child.CorrelationId,
            "worker moved to dead letter",
            CancellationToken.None);

        var continuation = await fixture.WaitForSingleQueuedRequestAsync("jarvis");
        Assert.Contains("Status: failed", continuation.Message, StringComparison.Ordinal);
        Assert.Contains("worker moved to dead letter", continuation.Message, StringComparison.Ordinal);
        Assert.Contains("Do not claim the delegated work succeeded", continuation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NestedStandaloneDelegation_UnwindsImmediateParents_AndOnlyRootIsVisible()
    {
        await using var fixture = await CoordinatorFixture.CreateAsync(postgres);
        var delegationAb = Guid.NewGuid().ToString("N");
        var delegationBc = Guid.NewGuid().ToString("N");
        var childB = new AgentRequest(
            AgentId: "worker-b",
            UserId: "u-1",
            Message: "B task",
            Channel: ChannelKind.App,
            RequestedAt: DateTimeOffset.UtcNow,
            CorrelationId: delegationAb,
            SuppressUserVisibleOutput: true,
            LoadConversationHistory: false,
            DelegationOwnerAgentId: "owner-a",
            WorkflowArtifactPlanId: "plan-nested",
            WorkflowArtifactNodeId: "source-node",
            DelegationParent: new StandaloneDelegationParentContext(
                SourceAgentId: "owner-a",
                SourceRunId: "run-a",
                SourceToolCallId: "call-a-b",
                SourceMessage: "Root user task",
                SourceCorrelationId: "root-correlation"));
        var childC = new AgentRequest(
            AgentId: "worker-c",
            UserId: "u-1",
            Message: "C subtask",
            Channel: ChannelKind.App,
            RequestedAt: DateTimeOffset.UtcNow,
            CorrelationId: delegationBc,
            SuppressUserVisibleOutput: true,
            LoadConversationHistory: false,
            DelegationOwnerAgentId: "owner-a",
            WorkflowArtifactPlanId: "plan-nested",
            WorkflowArtifactNodeId: "source-node",
            DelegationParent: new StandaloneDelegationParentContext(
                SourceAgentId: "worker-b",
                SourceRunId: "run-b",
                SourceToolCallId: "call-b-c",
                SourceMessage: "B task",
                SourceCorrelationId: delegationAb,
                SourceSuppressUserVisibleOutput: true,
                SourceLoadConversationHistory: false,
                SourceWorkflowArtifactPlanId: "plan-nested",
                SourceWorkflowArtifactNodeId: "source-node"));

        await fixture.EnqueueAndDequeueChildAsync(childB);
        await fixture.EnqueueAndDequeueChildAsync(childC);
        Assert.True((await fixture.Coordinator.ResolveWaitAsync(
            delegationAb,
            QueuedStatus(delegationAb),
            CancellationToken.None)).SuspendParent);
        Assert.True((await fixture.Coordinator.ResolveWaitAsync(
            delegationBc,
            QueuedStatus(delegationBc),
            CancellationToken.None)).SuspendParent);
        await fixture.Coordinator.StartAsync(CancellationToken.None);

        fixture.Notifier.Publish(new RunCompletedNotification(
            "run-c",
            "worker-c",
            delegationBc,
            RunStatus.Completed,
            "C result",
            null));
        var resumeB = await fixture.WaitForSingleQueuedRequestAsync("worker-b");
        Assert.True(resumeB.SuppressUserVisibleOutput);
        Assert.Equal(delegationAb, resumeB.CorrelationId);
        Assert.Equal("owner-a", resumeB.DelegationOwnerAgentId);
        Assert.Null(resumeB.WorkflowPlanId);
        Assert.Null(resumeB.WorkflowNodeId);
        Assert.Equal("plan-nested", resumeB.WorkflowArtifactPlanId);
        Assert.Equal("source-node", resumeB.WorkflowArtifactNodeId);

        fixture.Notifier.Publish(new RunCompletedNotification(
            "run-b-resume",
            "worker-b",
            delegationAb,
            RunStatus.Completed,
            "B synthesized result",
            null));
        var resumeA = await fixture.WaitForSingleQueuedRequestAsync("owner-a");
        Assert.False(resumeA.SuppressUserVisibleOutput);
        Assert.Equal("root-correlation", resumeA.CorrelationId);
        Assert.Equal("owner-a", resumeA.DelegationOwnerAgentId);
        Assert.Contains("B synthesized result", resumeA.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlanCancellation_CancelsWorkflowOwnedStandaloneContinuation()
    {
        await using var fixture = await CoordinatorFixture.CreateAsync(postgres);
        var child = CreateChildRequest();
        await fixture.EnqueueAndDequeueChildAsync(child);
        Assert.True((await fixture.Coordinator.ResolveWaitAsync(
            child.CorrelationId!,
            QueuedStatus(child.CorrelationId!),
            CancellationToken.None)).SuspendParent);

        var cancelled = await fixture.Coordinator.CancelForPlanAsync("plan-1", CancellationToken.None);

        Assert.Equal(1, cancelled);
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var tracked = Assert.Single(await db.StandaloneDelegations.AsNoTracking().ToListAsync());
        Assert.Equal(StandaloneDelegationDeliveryState.Cancelled.ToString(), tracked.DeliveryState);
        Assert.Equal("plan_cancelled", tracked.FailureReason);
        Assert.Empty(await db.QueueItems.AsNoTracking().Where(x => x.ProcessGeneration == null).ToListAsync());

        await fixture.Coordinator.StartAsync(CancellationToken.None);
        fixture.Notifier.Publish(new RunCompletedNotification(
            "child-run-late",
            "scribe",
            child.CorrelationId,
            RunStatus.Completed,
            "late result",
            null));
        await Task.Delay(100);
        Assert.Empty(await db.QueueItems.AsNoTracking().Where(x => x.ProcessGeneration == null).ToListAsync());
    }

    [Fact]
    public async Task InvalidParentMetadata_IsRejectedWithoutQueueOrTrackingSideEffects()
    {
        await using var fixture = await CoordinatorFixture.CreateAsync(postgres);
        var invalid = CreateChildRequest() with
        {
            CorrelationId = "not-a-delegation-id",
            SuppressUserVisibleOutput = false
        };

        using var scope = fixture.Services.CreateScope();
        var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
        await Assert.ThrowsAsync<InvalidStandaloneDelegationContextException>(
            () => queue.EnqueueAsync(invalid, invalid.CorrelationId, CancellationToken.None));
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        Assert.Empty(await db.QueueItems.AsNoTracking().Where(x => x.ProcessGeneration == null).ToListAsync());
        Assert.Empty(await db.StandaloneDelegations.AsNoTracking().ToListAsync());
    }

    private static AgentRequest CreateChildRequest(
        bool sourceSuppressed = false,
        bool sourceLoadsHistory = true)
    {
        var delegationId = Guid.NewGuid().ToString("N");
        return new AgentRequest(
            AgentId: "scribe",
            UserId: "u-1",
            Message: "Delegated child task",
            Channel: ChannelKind.App,
            RequestedAt: DateTimeOffset.UtcNow,
            JobId: "job-1",
            CorrelationId: delegationId,
            SuppressUserVisibleOutput: true,
            LoadConversationHistory: false,
            DelegationOwnerAgentId: "root-owner",
            DelegationParent: new StandaloneDelegationParentContext(
                SourceAgentId: "jarvis",
                SourceRunId: "source-run-1",
                SourceToolCallId: "tool-call-1",
                SourceMessage: "Original parent task",
                SourceCorrelationId: "outer-correlation",
                SourceJobId: "job-1",
                SourceWorkflowPlanId: "plan-1",
                SourceWorkflowNodeId: "node-b",
                SourceSuppressUserVisibleOutput: sourceSuppressed,
                SourceLoadConversationHistory: sourceLoadsHistory,
                SourceWorkflowArtifactPlanId: "plan-1",
                SourceWorkflowArtifactNodeId: "node-b"));
    }

    private static AgentDelegationStatusDocument QueuedStatus(string delegationId)
        => new(delegationId, "scribe", "u-1", "queued");

    private static AgentDelegationStatusDocument CompletedStatus(string delegationId, string finalText)
        => new(
            delegationId,
            "scribe",
            "u-1",
            "completed",
            ChildRunId: "child-run-1",
            FinalText: finalText,
            CompletedAt: DateTimeOffset.UtcNow,
            CorrelationId: delegationId);

    private static AgentDelegationStatusDocument FailedStatus(string delegationId, string failureReason)
        => new(
            delegationId,
            "scribe",
            "u-1",
            "failed",
            ChildRunId: "child-run-failed",
            CompletedAt: DateTimeOffset.UtcNow,
            FailureReason: failureReason,
            CorrelationId: delegationId);

    private sealed class MutableStatusResolver : IDelegationStatusResolver
    {
        public AgentDelegationStatusDocument? Status { get; set; }

        public Task<AgentDelegationStatusDocument> ResolveAsync(string delegationId, CancellationToken cancellationToken)
            => Task.FromResult(Status ?? QueuedStatus(delegationId));
    }

    private sealed class CoordinatorFixture : IAsyncDisposable
    {
        private CoordinatorFixture(
            ServiceProvider services,
            RunCompletedNotifier notifier,
            StandaloneDelegationCoordinator coordinator)
        {
            Services = services;
            Notifier = notifier;
            Coordinator = coordinator;
        }

        public ServiceProvider Services { get; }
        public RunCompletedNotifier Notifier { get; }
        public StandaloneDelegationCoordinator Coordinator { get; }

        public static async Task<CoordinatorFixture> CreateAsync(PostgresFixture postgres, MutableStatusResolver? statusResolver = null)
        {
            var connectionString = await postgres.CreateDatabaseConnectionStringAsync("standalone-delegation");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(connectionString));
            services.AddScoped<RouteQueue>();
            var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            }

            var notifier = new RunCompletedNotifier(NullLogger<RunCompletedNotifier>.Instance);
            var coordinator = new StandaloneDelegationCoordinator(
                provider.GetRequiredService<IServiceScopeFactory>(),
                notifier,
                statusResolver ?? new MutableStatusResolver(),
                new StubHttpClientFactory(),
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenParrot:SessionBaseUrl"] = "http://session.test"
                }).Build(),
                runEventHub: null,
                NullLogger<StandaloneDelegationCoordinator>.Instance);
            return new CoordinatorFixture(provider, notifier, coordinator);
        }

        public async Task EnqueueAndDequeueChildAsync(AgentRequest child)
        {
            using var scope = Services.CreateScope();
            var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(child, child.CorrelationId, CancellationToken.None);
            var dequeued = await queue.DequeueNextAnyAsync(CancellationToken.None);
            Assert.NotNull(dequeued);
            Assert.Equal(child.AgentId, dequeued!.Request.AgentId);
        }

        public async Task<AgentRequest> WaitForSingleQueuedRequestAsync(string agentId)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < deadline)
            {
                using var scope = Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
                var items = await db.QueueItems.AsNoTracking().Where(x => x.AgentId == agentId && x.ProcessGeneration == null).ToListAsync();
                if (items.Count == 1)
                {
                    var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
                    return (await queue.DequeueNextAnyAsync(CancellationToken.None))!.Request;
                }
                await Task.Delay(25);
            }
            throw new TimeoutException("Standalone delegation continuation was not queued.");
        }

        public async ValueTask DisposeAsync()
        {
            await Coordinator.StopAsync(CancellationToken.None);
            await Coordinator.DisposeAsync();
            await Services.DisposeAsync();
        }

        private sealed class StubHttpClientFactory : IHttpClientFactory
        {
            public HttpClient CreateClient(string name = "") => new(new OkHandler());

            private sealed class OkHandler : HttpMessageHandler
            {
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                    => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{}")
                    });
            }
        }
    }
}
