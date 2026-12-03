namespace OpenParrot.Shared.Contracts;

public enum RunStatus
{
    Queued,
    Running,
    WaitingForTool,
    Completed,
    Failed,
    DeadLettered,
    WaitingForInput
}

public enum RunStepType
{
    ModelRequest,
    ModelResponse,
    ToolCallRequested,
    ToolCallStarted,
    ToolCallCompleted,
    ToolCallFailed,
    FinalResponseStored,
    OutboundDeliveryRequested,
    OutboundDeliveryCompleted,
    DelegationQueued,
    DelegationStatusObserved,
    PlanCreated,
    PlanNodeQueued,
    PlanNodeCompleted,
    PlanCompleted,
    PlanResumeRequested,
    RunSuspended,
    RunResumeQueued,
    PlanNodeAppended
}

public sealed record Run(
    string RunId,
    string AgentId,
    string UserId,
    ChannelKind Channel,
    RunStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null,
    string? FailureReason = null,
    string? CorrelationId = null,
    string? JobId = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    decimal? EstimatedCost = null
,
    string? ChatSessionId = null)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record RunStep(
    string StepId,
    string RunId,
    int StepOrder,
    RunStepType StepType,
    string Status,
    string? Name,
    string? Input,
    string? Output,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt = null,
    string? Error = null,
    string? Provider = null,
    string? Model = null
);

public sealed record RunUpdate(
    RunStatus Status,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null,
    string? FailureReason = null
);

public sealed record RunAuthorityRecord(
    string RunId,
    string UserId,
    string AgentId,
    RunStatus Status);

public sealed record JobRunSummary(
    string RunId,
    string AgentId,
    string UserId,
    ChannelKind Channel,
    RunStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null,
    string? FailureReason = null,
    string? JobId = null,
    string? ResultSummary = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    decimal? EstimatedCost = null
)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record AgentDelegationEnqueueResult(
    string DelegationId,
    string SourceAgentId,
    string TargetAgentId,
    string UserId,
    ChannelKind Channel,
    string ParentRunId,
    string ParentToolCallId,
    string QueueRequestId,
    string QueueName,
    DateTimeOffset EnqueuedAt,
    string Status,
    string? ChildRunId = null,
    string? FinalText = null,
    DateTimeOffset? CompletedAt = null,
    string? FailureReason = null,
    string? PlanId = null,
    string? NodeId = null
);

public sealed record AgentDelegationStatusDocument(
    string DelegationId,
    string? TargetAgentId,
    string? UserId,
    string Status,
    string? ChildRunId = null,
    string? FinalText = null,
    DateTimeOffset? CompletedAt = null,
    string? FailureReason = null,
    string? CorrelationId = null
);
