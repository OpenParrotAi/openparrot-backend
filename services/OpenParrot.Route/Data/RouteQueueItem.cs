namespace OpenParrot.Route.Data;

public sealed class RouteQueueItem
{
    public long Id { get; set; }
    public string? ProcessGeneration { get; set; }
    public DateTimeOffset? ClaimedAt { get; set; }
    public string? RunId { get; set; }
    public bool ExecutionCompleted { get; set; }
    public string? ChatSessionId { get; set; }
    public string? ProjectParentRunId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public string? JobId { get; set; }
    public string? CorrelationId { get; set; }
    public string? WorkflowPlanId { get; set; }
    public string? WorkflowNodeId { get; set; }
    public string? WorkflowArtifactPlanId { get; set; }
    public string? WorkflowArtifactNodeId { get; set; }
    public string? DelegationOwnerAgentId { get; set; }
    public required string Message { get; set; }
    public string? AttachmentsJson { get; set; }
    public int Channel { get; set; }
    public bool SuppressUserVisibleOutput { get; set; }
    public bool PersistRequestMessageToSession { get; set; }
    public bool LoadConversationHistory { get; set; }
    public int Purpose { get; set; }
    public string? HistoryCompressionOperationId { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset EnqueuedAt { get; set; }
}

public sealed class DeadLetterItem
{
    public long? ClaimedQueueItemId { get; set; }
    public long Id { get; set; }
    public string? ChatSessionId { get; set; }
    public string? ProjectParentRunId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public string? JobId { get; set; }
    public string? CorrelationId { get; set; }
    public string? WorkflowPlanId { get; set; }
    public string? WorkflowNodeId { get; set; }
    public string? WorkflowArtifactPlanId { get; set; }
    public string? WorkflowArtifactNodeId { get; set; }
    public string? DelegationOwnerAgentId { get; set; }
    public required string Message { get; set; }
    public string? AttachmentsJson { get; set; }
    public int Channel { get; set; }
    public bool SuppressUserVisibleOutput { get; set; }
    public bool PersistRequestMessageToSession { get; set; }
    public bool LoadConversationHistory { get; set; }
    public int Purpose { get; set; }
    public string? HistoryCompressionOperationId { get; set; }
    public int AttemptCount { get; set; }
    public required string LastError { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset FailedAt { get; set; }
}

public sealed class ScheduledJobStateEntity
{
    public long Id { get; set; }
    public required string AgentId { get; set; }
    public required string JobId { get; set; }
    public DateTimeOffset? LastScheduledAt { get; set; }
    public DateTimeOffset? LastEnqueuedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class RouteIdempotencyRecord
{
    public long Id { get; set; }
    public string? UserId { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string RequestHash { get; set; }
    public required string RequestId { get; set; }
    public required string AgentId { get; set; }
    public required string QueueName { get; set; }
    public DateTimeOffset EnqueuedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class RouteScopeGateEntity
{
    public long Id { get; set; }
    public string? ChatSessionId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public int Channel { get; set; }
    public required string CompressionOperationId { get; set; }
    public DateTimeOffset LeaseExpiresAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class RouteChatActivity
{
    public long QueueItemId { get; set; }
    public required string ChatSessionId { get; set; }
}
