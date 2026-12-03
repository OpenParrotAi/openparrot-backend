using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Attachments;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

public sealed record RouteRetentionCleanupResult(
    DateTimeOffset Cutoff,
    DateTimeOffset CleanedAt,
    int DeletedDeadLetterCount,
    int DeletedAttachmentFileCount,
    int DeletedWorkflowRunArtifactDirectoryCount = 0);

public sealed record RouteWorkItem(
    long QueueItemId,
    AgentRequest Request,
    int AttemptCount
);

public sealed record RouteEnqueueResult(
    RoutedRequest Request,
    bool IsDuplicate
);

public sealed record DeadLetterReplayResult(
    int ReplayedCount,
    IReadOnlyList<long> DeadLetterIds,
    IReadOnlyList<string> RequestIds);

public sealed class RouteIdempotencyConflictException(string idempotencyKey)
    : InvalidOperationException($"Idempotency key '{idempotencyKey}' was already used for a different route request.");

public sealed class InvalidStandaloneDelegationContextException(string message)
    : InvalidOperationException(message);

public sealed class RouteScopeLockedException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

public sealed class RouteQueue(RouteDbContext dbContext, RouteUsageLimitGuard? usageLimitGuard = null, ChatSessionClient? chatSessions = null, RouteExecutionContext? executionContext = null, IUserLifecycleClient? userLifecycle = null)
{
    public async Task<RouteEnqueueResult> EnqueueAsync(AgentRequest request, string? idempotencyKey, CancellationToken cancellationToken)
    {
        if (userLifecycle is not null && !await userLifecycle.IsActiveAsync(request.UserId, cancellationToken))
            throw new InvalidOperationException("The account is disabled.");
        if (chatSessions is not null) request = await chatSessions.ResolveAsync(request, cancellationToken);
        ValidateStandaloneDelegationContext(request);
        var normalizedKey = OpenParrot.Shared.Security.OpenParrotSecurity.NormalizeIdempotencyKey(idempotencyKey);
        var requestHash = normalizedKey is null ? null : ComputeRequestHash(request);

        // A scheduler may own the transaction so queue insertion and its durable
        // occurrence checkpoint become visible together. Only commit our own.
        await using var tx = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        await LockChatScopeAsync(request.ChatSessionId, cancellationToken);
        await RemoveExpiredScopeGatesAsync(cancellationToken);
        var activeGate = await dbContext.ScopeGates.SingleOrDefaultAsync(
            x => (request.ChatSessionId != null ? x.ChatSessionId == request.ChatSessionId : x.ChatSessionId == null && x.AgentId == request.AgentId && x.UserId == request.UserId && x.Channel == (int)request.Channel),
            cancellationToken);
        if (activeGate is not null
            && (request.Purpose != AgentRequestPurpose.HistoryCompression
                || !string.Equals(activeGate.CompressionOperationId, request.HistoryCompressionOperationId, StringComparison.Ordinal)))
        {
            throw new RouteScopeLockedException(
                "chat_history_compression_in_progress",
                "Chat-history compression is in progress for this conversation.");
        }

        if (normalizedKey is not null)
        {
            var existing = await dbContext.RouteIdempotencyRecords
                .SingleOrDefaultAsync(x => x.IdempotencyKey == normalizedKey, cancellationToken);
            if (existing is not null)
            {
                if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    throw new RouteIdempotencyConflictException(normalizedKey);
                }

                if (tx is not null)
                    await tx.CommitAsync(cancellationToken);
                return new RouteEnqueueResult(
                    new RoutedRequest(existing.RequestId, existing.AgentId, existing.QueueName, existing.EnqueuedAt),
                    IsDuplicate: true);
            }
        }

        if (usageLimitGuard is not null)
        {
            await usageLimitGuard.EnsureNotExceededAsync(request, cancellationToken);
        }

        var entity = new RouteQueueItem
        {
            AgentId = request.AgentId,
            UserId = request.UserId,
            JobId = request.JobId,
            CorrelationId = request.CorrelationId,
            WorkflowPlanId = request.WorkflowPlanId,
            WorkflowNodeId = request.WorkflowNodeId,
            WorkflowArtifactPlanId = ResolveWorkflowArtifactPlanId(request),
            WorkflowArtifactNodeId = ResolveWorkflowArtifactNodeId(request),
            DelegationOwnerAgentId = request.DelegationOwnerAgentId,
            Message = request.Message,
            AttachmentsJson = SerializeAttachments(request.Attachments),
            Channel = (int)request.Channel,
            SuppressUserVisibleOutput = request.SuppressUserVisibleOutput,
            PersistRequestMessageToSession = request.PersistRequestMessageToSession,
            LoadConversationHistory = request.LoadConversationHistory,
            Purpose = (int)request.Purpose,
            ChatSessionId = request.ChatSessionId,
            ProjectParentRunId = request.ProjectParentRunId,
            HistoryCompressionOperationId = request.HistoryCompressionOperationId,
            AttemptCount = 0,
            RequestedAt = request.RequestedAt,
            EnqueuedAt = DateTimeOffset.UtcNow
        };

        dbContext.QueueItems.Add(entity);

        if (request.DelegationParent is { } parent)
        {
            dbContext.StandaloneDelegations.Add(new StandaloneDelegationEntity
            {
                DelegationId = request.CorrelationId!,
                ChatSessionId = request.ChatSessionId,
                SourceAgentId = parent.SourceAgentId.Trim(),
                TargetAgentId = request.AgentId,
                OwnerAgentId = string.IsNullOrWhiteSpace(request.DelegationOwnerAgentId)
                    ? parent.SourceAgentId.Trim()
                    : request.DelegationOwnerAgentId.Trim(),
                UserId = request.UserId,
                SourceRunId = parent.SourceRunId.Trim(),
                SourceToolCallId = parent.SourceToolCallId.Trim(),
                SourceMessage = parent.SourceMessage,
                SourceCorrelationId = NormalizeNullable(parent.SourceCorrelationId),
                SourceJobId = NormalizeNullable(parent.SourceJobId),
                SourceWorkflowPlanId = NormalizeNullable(parent.SourceWorkflowPlanId),
                SourceWorkflowNodeId = NormalizeNullable(parent.SourceWorkflowNodeId),
                SourceWorkflowArtifactPlanId = NormalizeNullable(parent.SourceWorkflowArtifactPlanId),
                SourceWorkflowArtifactNodeId = NormalizeNullable(parent.SourceWorkflowArtifactNodeId),
                Channel = (int)request.Channel,
                SourceSuppressUserVisibleOutput = parent.SourceSuppressUserVisibleOutput,
                SourceLoadConversationHistory = parent.SourceLoadConversationHistory,
                DeliveryState = StandaloneDelegationDeliveryState.AwaitingInline.ToString(),
                ChildStatus = "queued",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        if (normalizedKey is not null && requestHash is not null)
        {
            dbContext.RouteIdempotencyRecords.Add(new RouteIdempotencyRecord
            {
                IdempotencyKey = normalizedKey,
                RequestHash = requestHash,
                RequestId = entity.Id.ToString(CultureInfo.InvariantCulture),
                UserId = entity.UserId,
                AgentId = entity.AgentId,
                QueueName = entity.AgentId,
                EnqueuedAt = entity.EnqueuedAt,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        return new RouteEnqueueResult(new RoutedRequest(
            RequestId: entity.Id.ToString(),
            AgentId: entity.AgentId,
            QueueName: entity.AgentId,
            EnqueuedAt: entity.EnqueuedAt
        ), IsDuplicate: false);
    }

    public Task<RouteEnqueueResult> EnqueueAsync(AgentRequest request, CancellationToken cancellationToken) =>
        EnqueueAsync(request, request.CorrelationId, cancellationToken);

    public async Task AcquireCompressionGateAsync(HistoryCompressionGateRequest request, CancellationToken cancellationToken)
    {
        await using var tx = await dbContext.Database.BeginTransactionAsync(request.ChatSessionId is null ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted, cancellationToken);
        await LockChatScopeAsync(request.ChatSessionId, cancellationToken);
        await RemoveExpiredScopeGatesAsync(cancellationToken);
        var gate = await dbContext.ScopeGates.SingleOrDefaultAsync(
            x => (request.ChatSessionId != null ? x.ChatSessionId == request.ChatSessionId : x.ChatSessionId == null && x.AgentId == request.AgentId && x.UserId == request.UserId && x.Channel == (int)request.Channel),
            cancellationToken);
        if (gate is not null && !string.Equals(gate.CompressionOperationId, request.OperationId, StringComparison.Ordinal))
        {
            throw new RouteScopeLockedException("chat_history_compression_in_progress", "Chat-history compression is already in progress.");
        }
        var hasQueuedWork = await dbContext.QueueItems.AnyAsync(
            x => x.ChatSessionId == request.ChatSessionId && x.AgentId == request.AgentId && x.UserId == request.UserId && x.Channel == (int)request.Channel && x.Purpose == (int)AgentRequestPurpose.Conversation,
            cancellationToken);
        if (hasQueuedWork)
        {
            throw new RouteScopeLockedException("chat_not_idle", "Wait for queued agent activity to finish before compressing chat history.");
        }
        if (gate is null && request.ChatSessionId is not null && (await dbContext.ChatActivities.AnyAsync(x => x.ChatSessionId == request.ChatSessionId, cancellationToken)
            || await dbContext.QueueItems.AnyAsync(x => x.ChatSessionId == request.ChatSessionId, cancellationToken)
            || await dbContext.DelegationPlans.AnyAsync(x => x.ChatSessionId == request.ChatSessionId && (x.Status != "Completed" && x.Status != "Failed" && x.Status != "Cancelled" || x.Status != "Cancelled" && x.ResumeRunId != null && x.ResumeEnqueuedAt == null), cancellationToken)
            || await dbContext.StandaloneDelegations.AnyAsync(x => x.ChatSessionId == request.ChatSessionId && (x.DeliveryState == "AwaitingInline" || x.DeliveryState == "ParentSuspended" || x.DeliveryState == "ResumeQueued" && x.ResumeRequestId == null), cancellationToken)))
            throw new RouteScopeLockedException("chat_not_idle", "Wait for queued or running chat activity to finish.");

        if (gate is null)
        {
            dbContext.ScopeGates.Add(new RouteScopeGateEntity
            {
                ChatSessionId = request.ChatSessionId,
                AgentId = request.AgentId,
                UserId = request.UserId,
                Channel = (int)request.Channel,
                CompressionOperationId = request.OperationId,
                LeaseExpiresAt = request.OperationId.StartsWith("delete-", StringComparison.Ordinal) ? DateTimeOffset.MaxValue : DateTimeOffset.UtcNow.AddMinutes(15),
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        else
        {
            gate.LeaseExpiresAt = request.OperationId.StartsWith("delete-", StringComparison.Ordinal) ? DateTimeOffset.MaxValue : DateTimeOffset.UtcNow.AddMinutes(15);
            gate.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task ReleaseCompressionGateAsync(string operationId, CancellationToken cancellationToken)
    {
        var gates = await dbContext.ScopeGates.Where(x => x.CompressionOperationId == operationId).ToListAsync(cancellationToken);
        if (gates.Count == 0) return;
        dbContext.ScopeGates.RemoveRange(gates);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetActiveChatIdsAsync(string userId, IReadOnlyList<string> chatIds, CancellationToken ct)
    {
        var ids = await dbContext.QueueItems.Where(x => x.UserId == userId && x.ChatSessionId != null && chatIds.Contains(x.ChatSessionId)).Select(x => x.ChatSessionId!).Distinct().ToListAsync(ct);
        ids.AddRange(await dbContext.DelegationPlans.Where(x => x.OwnerUserId == userId && x.ChatSessionId != null && chatIds.Contains(x.ChatSessionId)
            && (x.Status != "Completed" && x.Status != "Failed" && x.Status != "Cancelled" || x.Status != "Cancelled" && x.ResumeRunId != null && x.ResumeEnqueuedAt == null))
            .Select(x => x.ChatSessionId!).Distinct().ToListAsync(ct));
        ids.AddRange(await dbContext.StandaloneDelegations.Where(x => x.UserId == userId && x.ChatSessionId != null && chatIds.Contains(x.ChatSessionId)
            && (x.DeliveryState == "AwaitingInline" || x.DeliveryState == "ParentSuspended" || x.DeliveryState == "ResumeQueued" && x.ResumeRequestId == null))
            .Select(x => x.ChatSessionId!).Distinct().ToListAsync(ct));
        // Connect supplies IDs from its authenticated user's Session list.
        ids.AddRange(await dbContext.ChatActivities.Where(x => chatIds.Contains(x.ChatSessionId)).Select(x => x.ChatSessionId).Distinct().ToListAsync(ct));
        return ids.Distinct().ToArray();
    }

    private Task LockChatScopeAsync(string? id, CancellationToken ct) => id is null ? Task.CompletedTask
        : dbContext.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({id}, 0))", ct);

    public async Task CompleteChatActivityAsync(long queueItemId, CancellationToken ct)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        await dbContext.QueueItems.Where(x => x.Id == queueItemId && x.ProcessGeneration != null).ExecuteDeleteAsync(ct);
        await dbContext.ChatActivities.Where(x => x.QueueItemId == queueItemId).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public Task ReleaseClaimForReconciliationAsync(long queueItemId, CancellationToken ct) => dbContext.QueueItems
        .Where(x => x.Id == queueItemId && x.ProcessGeneration != null)
        .ExecuteUpdateAsync(x => x.SetProperty(row => row.ProcessGeneration, "reconciliation-pending"), ct);

    public Task MarkExecutionCompletedAsync(long queueItemId, CancellationToken ct) => dbContext.QueueItems
        .Where(x => x.Id == queueItemId && x.ProcessGeneration != null)
        .ExecuteUpdateAsync(x => x.SetProperty(row => row.ExecutionCompleted, true), ct);


    private async Task RemoveExpiredScopeGatesAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        await dbContext.ScopeGates.Where(x => x.LeaseExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<RouteWorkItem?> DequeueNextAnyAsync(CancellationToken cancellationToken)
    {
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var next = (await dbContext.QueueItems
            .FromSqlRaw(@"SELECT * FROM ""RouteQueueItems"" WHERE ""ProcessGeneration"" IS NULL ORDER BY ""Id"" FOR UPDATE SKIP LOCKED LIMIT 1")
            .ToListAsync(cancellationToken))
            .FirstOrDefault();

        if (next is null)
        {
            return null;
        }

        await LockChatScopeAsync(next.ChatSessionId, cancellationToken);
        if (next.ChatSessionId is not null) dbContext.ChatActivities.Add(new RouteChatActivity { QueueItemId = next.Id, ChatSessionId = next.ChatSessionId });
        next.ProcessGeneration = executionContext?.ProcessGeneration ?? RouteExecutionContext.DefaultGeneration;
        next.ClaimedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new RouteWorkItem(
            QueueItemId: next.Id,
            Request: new AgentRequest(
                AgentId: next.AgentId,
                UserId: next.UserId,
                Message: next.Message,
                Channel: (ChannelKind)next.Channel,
                RequestedAt: next.RequestedAt,
                JobId: next.JobId,
                CorrelationId: next.CorrelationId,
                Attachments: DeserializeAttachments(next.AttachmentsJson),
                SuppressUserVisibleOutput: next.SuppressUserVisibleOutput,
                PersistRequestMessageToSession: next.PersistRequestMessageToSession,
                LoadConversationHistory: next.LoadConversationHistory,
                WorkflowPlanId: next.WorkflowPlanId,
                WorkflowNodeId: next.WorkflowNodeId,
                DelegationOwnerAgentId: next.DelegationOwnerAgentId,
                WorkflowArtifactPlanId: next.WorkflowArtifactPlanId,
                WorkflowArtifactNodeId: next.WorkflowArtifactNodeId,
                Purpose: (AgentRequestPurpose)next.Purpose,
                ChatSessionId: next.ChatSessionId, ProjectParentRunId: next.ProjectParentRunId,
            HistoryCompressionOperationId: next.HistoryCompressionOperationId),
            AttemptCount: next.AttemptCount
        );
    }

    public async Task RequeueAsync(RouteWorkItem failedItem, CancellationToken cancellationToken)
    {
        var entity = new RouteQueueItem
        {
            AgentId = failedItem.Request.AgentId,
            UserId = failedItem.Request.UserId,
            JobId = failedItem.Request.JobId,
            CorrelationId = failedItem.Request.CorrelationId,
            WorkflowPlanId = failedItem.Request.WorkflowPlanId,
            WorkflowNodeId = failedItem.Request.WorkflowNodeId,
            WorkflowArtifactPlanId = failedItem.Request.WorkflowArtifactPlanId,
            WorkflowArtifactNodeId = failedItem.Request.WorkflowArtifactNodeId,
            DelegationOwnerAgentId = failedItem.Request.DelegationOwnerAgentId,
            Message = failedItem.Request.Message,
            AttachmentsJson = SerializeAttachments(failedItem.Request.Attachments),
            Channel = (int)failedItem.Request.Channel,
            SuppressUserVisibleOutput = failedItem.Request.SuppressUserVisibleOutput,
            PersistRequestMessageToSession = failedItem.Request.PersistRequestMessageToSession,
            LoadConversationHistory = failedItem.Request.LoadConversationHistory,
            Purpose = (int)failedItem.Request.Purpose,
            ChatSessionId = failedItem.Request.ChatSessionId,
            ProjectParentRunId = failedItem.Request.ProjectParentRunId,
            HistoryCompressionOperationId = failedItem.Request.HistoryCompressionOperationId,
            AttemptCount = failedItem.AttemptCount + 1,
            RequestedAt = failedItem.Request.RequestedAt,
            EnqueuedAt = DateTimeOffset.UtcNow
        };

        await RemoveClaimAsync(failedItem.QueueItemId, cancellationToken);
        dbContext.QueueItems.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task MoveToDeadLetterAsync(RouteWorkItem failedItem, string lastError, CancellationToken cancellationToken)
    {
        if (await dbContext.DeadLetters.AnyAsync(x => x.ClaimedQueueItemId == failedItem.QueueItemId, cancellationToken)) return;
        var entity = new DeadLetterItem
        {
            ClaimedQueueItemId = failedItem.QueueItemId,
            AgentId = failedItem.Request.AgentId,
            UserId = failedItem.Request.UserId,
            JobId = failedItem.Request.JobId,
            CorrelationId = failedItem.Request.CorrelationId,
            WorkflowPlanId = failedItem.Request.WorkflowPlanId,
            WorkflowNodeId = failedItem.Request.WorkflowNodeId,
            WorkflowArtifactPlanId = failedItem.Request.WorkflowArtifactPlanId,
            WorkflowArtifactNodeId = failedItem.Request.WorkflowArtifactNodeId,
            DelegationOwnerAgentId = failedItem.Request.DelegationOwnerAgentId,
            Message = failedItem.Request.Message,
            AttachmentsJson = SerializeAttachments(failedItem.Request.Attachments),
            Channel = (int)failedItem.Request.Channel,
            SuppressUserVisibleOutput = failedItem.Request.SuppressUserVisibleOutput,
            PersistRequestMessageToSession = failedItem.Request.PersistRequestMessageToSession,
            LoadConversationHistory = failedItem.Request.LoadConversationHistory,
            Purpose = (int)failedItem.Request.Purpose,
            ChatSessionId = failedItem.Request.ChatSessionId,
            ProjectParentRunId = failedItem.Request.ProjectParentRunId,
            HistoryCompressionOperationId = failedItem.Request.HistoryCompressionOperationId,
            AttemptCount = failedItem.AttemptCount + 1,
            LastError = string.IsNullOrWhiteSpace(lastError) ? "unknown failure" : lastError,
            RequestedAt = failedItem.Request.RequestedAt,
            FailedAt = DateTimeOffset.UtcNow
        };

        dbContext.DeadLetters.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveClaimAsync(long id, CancellationToken ct)
    {
        var row = await dbContext.QueueItems.SingleOrDefaultAsync(x => x.Id == id && x.ProcessGeneration != null, ct);
        if (row is not null) dbContext.QueueItems.Remove(row);
        var activity = await dbContext.ChatActivities.FindAsync([id], ct);
        if (activity is not null) dbContext.ChatActivities.Remove(activity);
    }

    public Task<bool> IsExecutionCompletedAsync(long id, CancellationToken ct) => dbContext.QueueItems
        .AnyAsync(x => x.Id == id && x.ExecutionCompleted, ct);

    public async Task<IReadOnlyList<DeadLetterItem>> ListDeadLettersAsync(string? agentId, int limit, CancellationToken cancellationToken)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        var query = dbContext.DeadLetters.AsQueryable();

        if (!string.IsNullOrWhiteSpace(agentId))
        {
            query = query.Where(x => x.AgentId == agentId);
        }

        return await query
            .OrderByDescending(x => x.Id)
            .Take(safeLimit)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> DeleteDeadLetterAsync(long id, CancellationToken cancellationToken)
    {
        var entity = await dbContext.DeadLetters.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (entity is null)
        {
            return false;
        }

        dbContext.DeadLetters.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<DeadLetterReplayResult?> ReplayDeadLetterAsync(long id, CancellationToken cancellationToken)
    {
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var entity = await dbContext.DeadLetters.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        await EnsureReplayChatAvailableAsync(entity.ChatSessionId, cancellationToken);
        var queueItem = CreateQueueItemForReplay(entity);
        dbContext.QueueItems.Add(queueItem);
        dbContext.DeadLetters.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new DeadLetterReplayResult(1, [id], [queueItem.Id.ToString(CultureInfo.InvariantCulture)]);
    }

    public async Task<DeadLetterReplayResult> ReplayDeadLettersAsync(string? agentId, CancellationToken cancellationToken)
    {
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var query = dbContext.DeadLetters.AsQueryable();
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            query = query.Where(x => x.AgentId == agentId);
        }

        var entities = await query.OrderBy(x => x.Id).ToListAsync(cancellationToken);
        if (entities.Count == 0)
        {
            await tx.CommitAsync(cancellationToken);
            return new DeadLetterReplayResult(0, [], []);
        }

        foreach (var chatId in entities.Select(x => x.ChatSessionId).Where(x => x != null).Distinct().OrderBy(x => x))
            await EnsureReplayChatAvailableAsync(chatId, cancellationToken);
        var queueItems = entities.Select(CreateQueueItemForReplay).ToArray();
        dbContext.QueueItems.AddRange(queueItems);
        dbContext.DeadLetters.RemoveRange(entities);
        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new DeadLetterReplayResult(
            queueItems.Length,
            entities.Select(x => x.Id).ToArray(),
            queueItems.Select(x => x.Id.ToString(CultureInfo.InvariantCulture)).ToArray());
    }

    public async Task<int> DeleteDeadLettersAsync(string? agentId, CancellationToken cancellationToken)
    {
        var query = dbContext.DeadLetters.AsQueryable();
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            query = query.Where(x => x.AgentId == agentId);
        }

        var entities = await query.ToListAsync(cancellationToken);
        if (entities.Count == 0)
        {
            return 0;
        }

        dbContext.DeadLetters.RemoveRange(entities);
        await dbContext.SaveChangesAsync(cancellationToken);
        return entities.Count;
    }

    private async Task EnsureReplayChatAvailableAsync(string? chatId, CancellationToken ct)
    {
        if (chatId is null) return;
        await LockChatScopeAsync(chatId, ct);
        if (await dbContext.ScopeGates.AnyAsync(x => x.ChatSessionId == chatId && x.LeaseExpiresAt > DateTimeOffset.UtcNow, ct))
            throw new RouteScopeLockedException("chat_unavailable", "This chat is locked or deleted; its failed requests cannot be replayed.");
    }

    private static RouteQueueItem CreateQueueItemForReplay(DeadLetterItem entity) => new()
    {
        AgentId = entity.AgentId,
        UserId = entity.UserId,
        JobId = entity.JobId,
        CorrelationId = entity.CorrelationId,
        WorkflowPlanId = entity.WorkflowPlanId,
        WorkflowNodeId = entity.WorkflowNodeId,
        WorkflowArtifactPlanId = entity.WorkflowArtifactPlanId,
        WorkflowArtifactNodeId = entity.WorkflowArtifactNodeId,
        DelegationOwnerAgentId = entity.DelegationOwnerAgentId,
        Message = entity.Message,
        AttachmentsJson = entity.AttachmentsJson,
        Channel = entity.Channel,
        SuppressUserVisibleOutput = entity.SuppressUserVisibleOutput,
        PersistRequestMessageToSession = entity.PersistRequestMessageToSession,
        LoadConversationHistory = entity.LoadConversationHistory,
        Purpose = entity.Purpose,
        ChatSessionId = entity.ChatSessionId,
            ProjectParentRunId = entity.ProjectParentRunId,
        HistoryCompressionOperationId = entity.HistoryCompressionOperationId,
        AttemptCount = 0,
        RequestedAt = entity.RequestedAt,
        EnqueuedAt = DateTimeOffset.UtcNow
    };

    private static string? ResolveWorkflowArtifactPlanId(AgentRequest request)
        => NormalizeNullable(request.WorkflowArtifactPlanId)
            ?? NormalizeNullable(request.WorkflowPlanId)
            ?? NormalizeNullable(request.DelegationParent?.SourceWorkflowArtifactPlanId)
            ?? NormalizeNullable(request.DelegationParent?.SourceWorkflowPlanId);

    private static string? ResolveWorkflowArtifactNodeId(AgentRequest request)
        => NormalizeNullable(request.WorkflowArtifactNodeId)
            ?? NormalizeNullable(request.WorkflowNodeId)
            ?? NormalizeNullable(request.DelegationParent?.SourceWorkflowArtifactNodeId)
            ?? NormalizeNullable(request.DelegationParent?.SourceWorkflowNodeId);

    public async Task<int> DeleteQueuedByCorrelationIdsAsync(IReadOnlyList<string> correlationIds, CancellationToken cancellationToken)
    {
        if (correlationIds.Count == 0)
        {
            return 0;
        }

        var normalized = correlationIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (normalized.Length == 0)
        {
            return 0;
        }

        var entities = await dbContext.QueueItems
            .Where(item => item.ProcessGeneration == null && item.CorrelationId != null && normalized.Contains(item.CorrelationId))
            .ToListAsync(cancellationToken);
        if (entities.Count == 0)
        {
            return 0;
        }

        dbContext.QueueItems.RemoveRange(entities);
        await dbContext.SaveChangesAsync(cancellationToken);
        return entities.Count;
    }

    public async Task<int> DeleteQueuedByRequestIdsAsync(IReadOnlyList<string> requestIds, CancellationToken cancellationToken)
    {
        var ids = requestIds
            .Select(id => long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? (long?)parsed : null)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();
        if (ids.Length == 0)
        {
            return 0;
        }

        var entities = await dbContext.QueueItems
            .Where(item => item.ProcessGeneration == null && ids.Contains(item.Id))
            .ToListAsync(cancellationToken);
        if (entities.Count == 0)
        {
            return 0;
        }

        dbContext.QueueItems.RemoveRange(entities);
        await dbContext.SaveChangesAsync(cancellationToken);
        return entities.Count;
    }

    public async Task<RouteRetentionCleanupResult> CleanupExpiredDeadLettersAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var deletedDeadLetterCount = await dbContext.DeadLetters
            .Where(deadLetter => deadLetter.FailedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        return new RouteRetentionCleanupResult(cutoff, DateTimeOffset.UtcNow, deletedDeadLetterCount, 0);
    }

    public async Task<AttachmentReferencePage> GetAttachmentReferencesAsync(string? cursor, int? limit, IConfiguration config, CancellationToken cancellationToken)
    {
        var queueJson = await dbContext.QueueItems.AsNoTracking()
            .Where(item => item.AttachmentsJson != null)
            .Select(item => item.AttachmentsJson)
            .ToListAsync(cancellationToken);
        var deadLetterJson = await dbContext.DeadLetters.AsNoTracking()
            .Where(item => item.AttachmentsJson != null)
            .Select(item => item.AttachmentsJson)
            .ToListAsync(cancellationToken);
        var root = AttachmentStorageLocator.ResolveRootPath(config);
        return AttachmentReferenceCodec.Page(
            queueJson.Concat(deadLetterJson).SelectMany(json => AttachmentReferenceCodec.ExtractStorageKeys(json, root)),
            cursor,
            limit);
    }

    private static string? SerializeAttachments(IReadOnlyList<MessageAttachment>? attachments)
    {
        return attachments is { Count: > 0 }
            ? JsonSerializer.Serialize(attachments, JsonOptions)
            : null;
    }

    private static IReadOnlyList<MessageAttachment>? DeserializeAttachments(string? attachmentsJson)
    {
        if (string.IsNullOrWhiteSpace(attachmentsJson))
        {
            return null;
        }

        try
        {
            var attachments = JsonSerializer.Deserialize<List<MessageAttachment>>(attachmentsJson, JsonOptions);
            return attachments is { Count: > 0 } ? attachments : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ComputeRequestHash(AgentRequest request)
    {
        var json = JsonSerializer.Serialize(request, JsonOptions);
        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(hash);
    }

    private static void ValidateStandaloneDelegationContext(AgentRequest request)
    {
        if (request.DelegationParent is not { } parent)
        {
            return;
        }

        if (!Guid.TryParseExact(request.CorrelationId, "N", out _))
        {
            throw new InvalidStandaloneDelegationContextException(
                "Standalone delegation parent metadata requires correlationId to be the generated 32-character delegation ID.");
        }

        if (!request.SuppressUserVisibleOutput)
        {
            throw new InvalidStandaloneDelegationContextException(
                "Standalone delegated child requests must suppress user-visible output.");
        }

        if (string.IsNullOrWhiteSpace(parent.SourceAgentId)
            || string.IsNullOrWhiteSpace(parent.SourceRunId)
            || string.IsNullOrWhiteSpace(parent.SourceToolCallId)
            || string.IsNullOrWhiteSpace(parent.SourceMessage))
        {
            throw new InvalidStandaloneDelegationContextException(
                "Standalone delegation parent metadata requires sourceAgentId, sourceRunId, sourceToolCallId, and sourceMessage.");
        }

        if (string.Equals(parent.SourceAgentId.Trim(), request.AgentId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidStandaloneDelegationContextException("Standalone delegation parent metadata cannot describe self-delegation.");
        }

        if (!string.IsNullOrWhiteSpace(parent.SourceWorkflowNodeId)
            && string.IsNullOrWhiteSpace(parent.SourceWorkflowPlanId))
        {
            throw new InvalidStandaloneDelegationContextException(
                "sourceWorkflowNodeId requires sourceWorkflowPlanId in standalone delegation parent metadata.");
        }

        if (!string.IsNullOrWhiteSpace(parent.SourceWorkflowArtifactNodeId)
            && string.IsNullOrWhiteSpace(parent.SourceWorkflowArtifactPlanId))
        {
            throw new InvalidStandaloneDelegationContextException(
                "sourceWorkflowArtifactNodeId requires sourceWorkflowArtifactPlanId in standalone delegation parent metadata.");
        }
    }

    private static string? NormalizeNullable(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
