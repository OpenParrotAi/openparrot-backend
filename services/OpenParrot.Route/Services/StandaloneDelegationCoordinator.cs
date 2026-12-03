using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

public sealed record StandaloneDelegationWaitResolution(
    bool SuspendParent,
    AgentDelegationStatusDocument Status);

public interface IStandaloneDelegationCoordinator
{
    Task<StandaloneDelegationWaitResolution> ResolveWaitAsync(
        string delegationId,
        AgentDelegationStatusDocument observedStatus,
        CancellationToken cancellationToken);

    Task RecordTerminalFailureAsync(
        string? delegationId,
        string failureReason,
        CancellationToken cancellationToken);

    Task<int> CancelForPlanAsync(string planId, CancellationToken cancellationToken);
}

/// <summary>
/// Delivers slow standalone delegation results back to the immediate delegator. Fast children are
/// consumed inline by the tool; slow children suspend their parent and are resumed through a
/// durable, idempotent queue request. Nested delegations therefore unwind one parent at a time.
/// </summary>
public sealed class StandaloneDelegationCoordinator(
    IServiceScopeFactory scopeFactory,
    IRunCompletedNotifier notifier,
    IDelegationStatusResolver statusResolver,
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    IRunEventHub? runEventHub,
    ILogger<StandaloneDelegationCoordinator> logger)
    : IStandaloneDelegationCoordinator, IHostedService, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private IDisposable? _subscription;
    private CancellationTokenSource? _stoppingCts;
    private Task? _reconcileLoop;
    private readonly object _lifecycleGate = new();
    private Task? _stopTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription = notifier.Subscribe(OnRunCompletedAsync);
        _stoppingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _reconcileLoop = Task.Run(() => RunReconcileLoopAsync(_stoppingCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycleGate)
        {
            return _stopTask ??= StopCoreAsync();
        }
    }

    public ValueTask DisposeAsync()
        => new(StopAsync(CancellationToken.None));

    private async Task StopCoreAsync()
    {
        _subscription?.Dispose();
        _subscription = null;
        var stoppingCts = _stoppingCts;
        var reconcileLoop = _reconcileLoop;
        _stoppingCts = null;
        _reconcileLoop = null;

        try
        {
            stoppingCts?.Cancel();
            if (reconcileLoop is not null)
            {
                try { await reconcileLoop; }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            stoppingCts?.Dispose();
        }
    }

    public async Task<StandaloneDelegationWaitResolution> ResolveWaitAsync(
        string delegationId,
        AgentDelegationStatusDocument observedStatus,
        CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var entity = await db.StandaloneDelegations
            .SingleOrDefaultAsync(x => x.DelegationId == delegationId, cancellationToken);
        if (entity is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new StandaloneDelegationWaitResolution(false, observedStatus);
        }

        var state = ParseState(entity.DeliveryState);
        if (state is StandaloneDelegationDeliveryState.Cancelled
            or StandaloneDelegationDeliveryState.ParentSuspended
            or StandaloneDelegationDeliveryState.ResumeQueued)
        {
            await transaction.CommitAsync(cancellationToken);
            return new StandaloneDelegationWaitResolution(true, ToStatus(entity, observedStatus));
        }

        if (state == StandaloneDelegationDeliveryState.InlineConsumed)
        {
            await transaction.CommitAsync(cancellationToken);
            return new StandaloneDelegationWaitResolution(false, ToStatus(entity, observedStatus));
        }

        if (IsTerminal(observedStatus))
        {
            ApplyTerminal(entity, observedStatus);
        }

        if (IsTerminal(entity.ChildStatus))
        {
            entity.DeliveryState = StandaloneDelegationDeliveryState.InlineConsumed.ToString();
            entity.DeliveredAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new StandaloneDelegationWaitResolution(false, ToStatus(entity, observedStatus));
        }

        entity.DeliveryState = StandaloneDelegationDeliveryState.ParentSuspended.ToString();
        entity.SuspendedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new StandaloneDelegationWaitResolution(true, observedStatus);
    }

    public Task RecordTerminalFailureAsync(
        string? delegationId,
        string failureReason,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(delegationId))
        {
            return Task.CompletedTask;
        }

        return RecordTerminalAsync(
            delegationId,
            new AgentDelegationStatusDocument(
                delegationId,
                TargetAgentId: null,
                UserId: null,
                Status: "failed",
                CompletedAt: DateTimeOffset.UtcNow,
                FailureReason: failureReason,
                CorrelationId: delegationId),
            cancellationToken);
    }

    public async Task<int> CancelForPlanAsync(string planId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
        var records = await db.StandaloneDelegations
            .Where(x => (x.SourceWorkflowPlanId == planId || x.SourceWorkflowArtifactPlanId == planId)
                && x.DeliveryState != StandaloneDelegationDeliveryState.InlineConsumed.ToString()
                && x.DeliveryState != StandaloneDelegationDeliveryState.Cancelled.ToString())
            .ToListAsync(cancellationToken);
        if (records.Count == 0)
        {
            return 0;
        }

        var cancelledAt = DateTimeOffset.UtcNow;
        foreach (var record in records)
        {
            record.DeliveryState = StandaloneDelegationDeliveryState.Cancelled.ToString();
            record.FailureReason = "plan_cancelled";
            record.DeliveredAt = cancelledAt;
        }
        await db.SaveChangesAsync(cancellationToken);

        await queue.DeleteQueuedByCorrelationIdsAsync(records.Select(x => x.DelegationId).ToArray(), cancellationToken);
        await queue.DeleteQueuedByRequestIdsAsync(
            records.Select(x => x.ResumeRequestId).Where(x => !string.IsNullOrWhiteSpace(x)).Cast<string>().ToArray(),
            cancellationToken);

        foreach (var record in records)
        {
            await TryFinalizeCancelledSourceRunAsync(record, cancellationToken);
        }

        return records.Count;
    }

    private async Task OnRunCompletedAsync(RunCompletedNotification notification, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(notification.CorrelationId))
        {
            return;
        }

        await RecordTerminalAsync(
            notification.CorrelationId,
            new AgentDelegationStatusDocument(
                notification.CorrelationId,
                notification.AgentId,
                UserId: null,
                Status: notification.Status == RunStatus.Completed ? "completed" : "failed",
                ChildRunId: notification.RunId,
                FinalText: notification.FinalText,
                CompletedAt: DateTimeOffset.UtcNow,
                FailureReason: notification.FailureReason,
                CorrelationId: notification.CorrelationId),
            cancellationToken);
    }

    private async Task RecordTerminalAsync(
        string delegationId,
        AgentDelegationStatusDocument status,
        CancellationToken cancellationToken)
    {
        bool shouldQueueResume;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var entity = await db.StandaloneDelegations
                .SingleOrDefaultAsync(x => x.DelegationId == delegationId, cancellationToken);
            if (entity is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return;
            }

            ApplyTerminal(entity, status);
            shouldQueueResume = ParseState(entity.DeliveryState) == StandaloneDelegationDeliveryState.ParentSuspended;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        if (shouldQueueResume)
        {
            await EnsureResumeQueuedAsync(delegationId, cancellationToken);
        }
    }

    private async Task EnsureResumeQueuedAsync(string delegationId, CancellationToken cancellationToken)
    {
        const string resumePrefix = "standalone-delegation-resume-";
        var idempotencyKey = resumePrefix + delegationId;

        using var claimScope = scopeFactory.CreateScope();
        var claimDb = claimScope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var claimed = await claimDb.StandaloneDelegations
            .Where(x => x.DelegationId == delegationId
                && x.DeliveryState == StandaloneDelegationDeliveryState.ParentSuspended.ToString()
                && x.ResumeIdempotencyKey == null
                && (x.ChildStatus == "completed" || x.ChildStatus == "failed"))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.DeliveryState, StandaloneDelegationDeliveryState.ResumeQueued.ToString())
                .SetProperty(x => x.ResumeIdempotencyKey, idempotencyKey), cancellationToken);

        var entity = await claimDb.StandaloneDelegations
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.DelegationId == delegationId, cancellationToken);
        if (entity is null
            || ParseState(entity.DeliveryState) != StandaloneDelegationDeliveryState.ResumeQueued
            || entity.DeliveredAt is not null
            || string.IsNullOrWhiteSpace(entity.ResumeIdempotencyKey))
        {
            return;
        }

        if (!await SourceWorkflowAllowsResumeAsync(claimDb, entity, cancellationToken))
        {
            await claimDb.StandaloneDelegations
                .Where(x => x.Id == entity.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.DeliveryState, StandaloneDelegationDeliveryState.Cancelled.ToString())
                    .SetProperty(x => x.FailureReason, "plan_cancelled")
                    .SetProperty(x => x.DeliveredAt, DateTimeOffset.UtcNow), cancellationToken);
            await TryFinalizeCancelledSourceRunAsync(entity, cancellationToken);
            return;
        }

        var continuation = new AgentRequest(
            AgentId: entity.SourceAgentId,
            UserId: entity.UserId,
            Message: BuildContinuationMessage(entity),
            Channel: (ChannelKind)entity.Channel,
            RequestedAt: DateTimeOffset.UtcNow,
            JobId: entity.SourceJobId,
            CorrelationId: entity.SourceCorrelationId,
            SuppressUserVisibleOutput: entity.SourceSuppressUserVisibleOutput,
            PersistRequestMessageToSession: false,
            LoadConversationHistory: entity.SourceLoadConversationHistory,
            WorkflowPlanId: entity.SourceWorkflowPlanId,
            WorkflowNodeId: entity.SourceWorkflowNodeId,
            DelegationOwnerAgentId: entity.OwnerAgentId,
            WorkflowArtifactPlanId: entity.SourceWorkflowArtifactPlanId ?? entity.SourceWorkflowPlanId,
            WorkflowArtifactNodeId: entity.SourceWorkflowArtifactNodeId ?? entity.SourceWorkflowNodeId, ChatSessionId: entity.ChatSessionId, ProjectParentRunId: entity.SourceRunId);

        RouteEnqueueResult enqueueResult;
        try
        {
            var queue = claimScope.ServiceProvider.GetRequiredService<RouteQueue>();
            enqueueResult = await queue.EnqueueAsync(continuation, entity.ResumeIdempotencyKey, cancellationToken);
        }
        catch (UsageLimitExceededException ex)
        {
            logger.LogInformation(
                "Standalone delegation {DelegationId} completed, but source agent {SourceAgentId} cannot resume until usage is available: {Reason}",
                delegationId,
                entity.SourceAgentId,
                UsageLimitExceededException.BuildDetail(ex.Status));
            await claimDb.StandaloneDelegations
                .Where(x => x.Id == entity.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.DeliveryState, StandaloneDelegationDeliveryState.ParentSuspended.ToString())
                    .SetProperty(x => x.ResumeIdempotencyKey, (string?)null), cancellationToken);
            return;
        }

        await claimDb.StandaloneDelegations
            .Where(x => x.Id == entity.Id
                && x.DeliveryState == StandaloneDelegationDeliveryState.ResumeQueued.ToString())
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ResumeRequestId, enqueueResult.Request.RequestId)
                .SetProperty(x => x.DeliveredAt, DateTimeOffset.UtcNow), cancellationToken);

        if (entity.ChatSessionId is not null)
            await new ChatSessionClient(httpClientFactory, config).CompleteSuspendedRunAsync(entity.SourceRunId, cancellationToken);
        await TryRecordResumeQueuedAsync(entity, enqueueResult.Request.RequestId, cancellationToken);
        logger.LogInformation(
            "Standalone delegation {DelegationId} queued continuation {RequestId} for source agent {SourceAgentId} (claimed={Claimed}).",
            delegationId,
            enqueueResult.Request.RequestId,
            entity.SourceAgentId,
            claimed > 0);
    }

    private async Task RunReconcileLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileOnceAsync(cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Standalone delegation reconciliation failed.");
                try { await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            }
        }
    }

    internal async Task ReconcileOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<StandaloneDelegationEntity> pending;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            pending = await db.StandaloneDelegations
                .AsNoTracking()
                .Where(x => (x.DeliveryState == StandaloneDelegationDeliveryState.ParentSuspended.ToString()
                        || x.DeliveryState == StandaloneDelegationDeliveryState.ResumeQueued.ToString())
                    && x.DeliveredAt == null)
                .OrderBy(x => x.Id)
                .Take(200)
                .ToListAsync(cancellationToken);
        }

        foreach (var entity in pending)
        {
            if (ParseState(entity.DeliveryState) == StandaloneDelegationDeliveryState.ParentSuspended
                && !IsTerminal(entity.ChildStatus))
            {
                var status = await statusResolver.ResolveAsync(entity.DelegationId, cancellationToken);
                if (IsTerminal(status))
                {
                    var terminalStatus = await ResolveReconciledTerminalStatusAsync(status, cancellationToken);
                    if (terminalStatus is not null)
                    {
                        await RecordTerminalAsync(entity.DelegationId, terminalStatus, cancellationToken);
                    }
                }
                continue;
            }

            await EnsureResumeQueuedAsync(entity.DelegationId, cancellationToken);
        }
    }

    private async Task<AgentDelegationStatusDocument?> ResolveReconciledTerminalStatusAsync(
        AgentDelegationStatusDocument status,
        CancellationToken cancellationToken)
    {
        if (!AgentRunAttemptFailedException.IsRetryablePersistedFailure(status.FailureReason))
        {
            return status;
        }

        // A failed run with this marker is one worker attempt, not the delegation's terminal
        // result. Only a persisted dead letter proves that Route exhausted its retries. This
        // also prevents the periodic reconciler from racing the worker's requeue path.
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var deadLetterReason = await db.DeadLetters
            .AsNoTracking()
            .Where(x => x.CorrelationId == status.DelegationId)
            .OrderByDescending(x => x.Id)
            .Select(x => x.LastError)
            .FirstOrDefaultAsync(cancellationToken);
        return deadLetterReason is null
            ? null
            : status with { FailureReason = deadLetterReason };
    }

    private async Task<bool> SourceWorkflowAllowsResumeAsync(
        RouteDbContext db,
        StandaloneDelegationEntity entity,
        CancellationToken cancellationToken)
    {
        var sourcePlanId = entity.SourceWorkflowArtifactPlanId ?? entity.SourceWorkflowPlanId;
        if (string.IsNullOrWhiteSpace(sourcePlanId))
        {
            return true;
        }

        var status = await db.DelegationPlans
            .AsNoTracking()
            .Where(x => x.PlanId == sourcePlanId)
            .Select(x => x.Status)
            .SingleOrDefaultAsync(cancellationToken);
        return status is null
            || (status != DelegationPlanStatus.Cancelled.ToString()
                && status != DelegationPlanStatus.Completed.ToString()
                && status != DelegationPlanStatus.Failed.ToString());
    }

    private async Task TryRecordResumeQueuedAsync(
        StandaloneDelegationEntity entity,
        string requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var sessionBaseUrl = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
            using var response = await client.PostAsJsonAsync(
                $"{sessionBaseUrl}/api/runs/{Uri.EscapeDataString(entity.SourceRunId)}/steps",
                new RunStep(
                    StepId: Guid.NewGuid().ToString("N"),
                    RunId: entity.SourceRunId,
                    StepOrder: int.MaxValue,
                    StepType: RunStepType.RunResumeQueued,
                    Status: "queued",
                    Name: "agent_delegate",
                    Input: null,
                    Output: JsonSerializer.Serialize(new { entity.DelegationId, requestId }, JsonOptions),
                    StartedAt: DateTimeOffset.UtcNow,
                    CompletedAt: DateTimeOffset.UtcNow),
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug(
                    "Recording standalone delegation resume step returned HTTP {Status} for source run {RunId}.",
                    (int)response.StatusCode,
                    entity.SourceRunId);
            }
            runEventHub?.Publish(entity.SourceRunId, new RunEvent(
                "run.resume_queued",
                new { entity.SourceRunId, entity.DelegationId, requestId },
                DateTimeOffset.UtcNow));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to record standalone delegation resume for source run {RunId}.", entity.SourceRunId);
        }
    }

    private async Task TryFinalizeCancelledSourceRunAsync(
        StandaloneDelegationEntity entity,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var sessionBaseUrl = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
            using var response = await client.PutAsJsonAsync(
                $"{sessionBaseUrl}/api/runs/{Uri.EscapeDataString(entity.SourceRunId)}",
                new RunUpdate(RunStatus.Failed, CompletedAt: DateTimeOffset.UtcNow, FailureReason: "plan_cancelled"),
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug(
                    "Finalizing cancelled standalone delegation source run {RunId} returned HTTP {Status}.",
                    entity.SourceRunId,
                    (int)response.StatusCode);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to finalize cancelled standalone delegation source run {RunId}.", entity.SourceRunId);
        }
    }

    private static string BuildContinuationMessage(StandaloneDelegationEntity entity)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Continue the original work using the delegated result below. Do not delegate the same task again.");
        builder.AppendLine();
        builder.AppendLine("## Original work for this run");
        builder.AppendLine(entity.SourceMessage);
        builder.AppendLine();
        builder.AppendLine("## Delegated worker result");
        builder.Append("Delegation ID: ").AppendLine(entity.DelegationId);
        builder.Append("Target agent: ").AppendLine(entity.TargetAgentId);
        builder.Append("Status: ").AppendLine(entity.ChildStatus ?? "unknown");
        if (!string.IsNullOrWhiteSpace(entity.FinalText))
        {
            builder.AppendLine();
            builder.AppendLine(entity.FinalText);
        }
        if (!string.IsNullOrWhiteSpace(entity.FailureReason))
        {
            builder.AppendLine();
            builder.Append("Failure: ").AppendLine(entity.FailureReason);
            builder.AppendLine("Do not claim the delegated work succeeded. Explain the failure or use an allowed fallback if one is available.");
        }
        return RoutePromptEnvelope.Wrap(RoutePromptKind.DelegationContinuation, builder.ToString());
    }

    private static void ApplyTerminal(
        StandaloneDelegationEntity entity,
        AgentDelegationStatusDocument status)
    {
        entity.ChildStatus = string.Equals(status.Status, "completed", StringComparison.OrdinalIgnoreCase)
            ? "completed"
            : "failed";
        entity.ChildRunId = status.ChildRunId ?? entity.ChildRunId;
        entity.FinalText = status.FinalText ?? entity.FinalText;
        entity.FailureReason = status.FailureReason ?? entity.FailureReason;
        entity.ChildCompletedAt = status.CompletedAt ?? DateTimeOffset.UtcNow;
    }

    private static AgentDelegationStatusDocument ToStatus(
        StandaloneDelegationEntity entity,
        AgentDelegationStatusDocument fallback)
        => new(
            entity.DelegationId,
            entity.TargetAgentId,
            entity.UserId,
            entity.ChildStatus ?? fallback.Status,
            entity.ChildRunId ?? fallback.ChildRunId,
            entity.FinalText ?? fallback.FinalText,
            entity.ChildCompletedAt ?? fallback.CompletedAt,
            entity.FailureReason ?? fallback.FailureReason,
            entity.DelegationId);

    private static bool IsTerminal(AgentDelegationStatusDocument status)
        => IsTerminal(status.Status);

    private static bool IsTerminal(string? status)
        => string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase);

    private static StandaloneDelegationDeliveryState ParseState(string state)
        => Enum.TryParse<StandaloneDelegationDeliveryState>(state, ignoreCase: true, out var parsed)
            ? parsed
            : StandaloneDelegationDeliveryState.AwaitingInline;
}
