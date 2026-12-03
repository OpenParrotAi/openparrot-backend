namespace OpenParrot.Session.Data;

public sealed class SessionHistoryCompressionOperationEntity
{
    public long Id { get; set; }
    public string? ChatSessionId { get; set; }
    public required string OperationId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public int Channel { get; set; }
    public int Status { get; set; }
    public long SnapshotSequence { get; set; }
    public long CompactThroughSequence { get; set; }
    public int RetainedTurnCount { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? WorkerId { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public int SummarizedMessageCount { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public int? EstimatedInputTokens { get; set; }
    public int? WarningThreshold { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
}
