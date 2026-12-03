namespace OpenParrot.Shared.Contracts;

public enum HistoryCompressionStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

public sealed record HistoryCompressionOperation(
    string OperationId,
    string AgentId,
    string UserId,
    ChannelKind Channel,
    HistoryCompressionStatus Status,
    long SnapshotSequence,
    long CompactThroughSequence,
    int RetainedTurnCount,
    DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null,
    int SummarizedMessageCount = 0,
    string? Provider = null,
    string? Model = null,
    int? InputTokens = null,
    int? OutputTokens = null,
    int? EstimatedInputTokens = null,
    int? WarningThreshold = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? ChatSessionId = null)
{
    public bool IsActive => Status is HistoryCompressionStatus.Queued or HistoryCompressionStatus.Running;
}

public sealed record HistoryCompressionStartRequest(
    string UserId,
    ChannelKind Channel,
    string OperationId,
    DateTimeOffset RequestedAt,
    string? ChatSessionId = null);

public sealed record HistoryCompressionGateRequest(
    string AgentId,
    string UserId,
    ChannelKind Channel,
    string OperationId,
    string? ChatSessionId = null);

public sealed record HistoryCompressionSource(
    HistoryCompressionOperation Operation,
    string? ExistingSummary,
    long? ExistingCompactedThroughSequence,
    IReadOnlyList<SessionMessage> Messages,
    IReadOnlyList<SessionMessage> RetainedMessages,
    int? PreviousInputTokens,
    int? WarningThreshold);

public sealed record HistoryCompressionRunningUpdate(
    string WorkerId,
    DateTimeOffset StartedAt);

public sealed record HistoryCompressionCompleteRequest(
    string Summary,
    string Provider,
    string Model,
    int? InputTokens,
    int? OutputTokens,
    int? EstimatedInputTokens,
    int SummarizedMessageCount,
    DateTimeOffset CompletedAt);

public sealed record HistoryCompressionFailureRequest(
    string ErrorCode,
    string ErrorMessage,
    DateTimeOffset CompletedAt,
    bool Cancelled = false);

public sealed record SessionModelContext(
    string? Summary,
    long? CompactedThroughSequence,
    IReadOnlyList<SessionMessage> Messages);
