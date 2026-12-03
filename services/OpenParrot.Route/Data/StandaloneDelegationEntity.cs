namespace OpenParrot.Route.Data;

public enum StandaloneDelegationDeliveryState
{
    AwaitingInline,
    ParentSuspended,
    InlineConsumed,
    ResumeQueued,
    Cancelled
}

/// <summary>
/// Route-owned delivery state for a standalone delegation. Unlike a delegation plan this record
/// has no workflow nodes or artifact directory; it exists only to deliver a slow child result back
/// to the immediate delegator exactly once.
/// </summary>
public sealed class StandaloneDelegationEntity
{
    public long Id { get; set; }
    public string? ChatSessionId { get; set; }
    public required string DelegationId { get; set; }
    public required string SourceAgentId { get; set; }
    public required string TargetAgentId { get; set; }
    public required string OwnerAgentId { get; set; }
    public required string UserId { get; set; }
    public required string SourceRunId { get; set; }
    public required string SourceToolCallId { get; set; }
    public required string SourceMessage { get; set; }
    public string? SourceCorrelationId { get; set; }
    public string? SourceJobId { get; set; }
    public string? SourceWorkflowPlanId { get; set; }
    public string? SourceWorkflowNodeId { get; set; }
    public string? SourceWorkflowArtifactPlanId { get; set; }
    public string? SourceWorkflowArtifactNodeId { get; set; }
    public int Channel { get; set; }
    public bool SourceSuppressUserVisibleOutput { get; set; }
    public bool SourceLoadConversationHistory { get; set; }
    public required string DeliveryState { get; set; }
    public string? ChildStatus { get; set; }
    public string? ChildRunId { get; set; }
    public string? FinalText { get; set; }
    public string? FailureReason { get; set; }
    public string? ResumeIdempotencyKey { get; set; }
    public string? ResumeRequestId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SuspendedAt { get; set; }
    public DateTimeOffset? ChildCompletedAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
}
