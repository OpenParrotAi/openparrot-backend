namespace OpenParrot.Shared.Contracts;

public enum SessionMessageRole
{
    User,
    Assistant,
    Tool
}

public enum SessionMessageKind
{
    User,
    Assistant,
    ToolResult,
    System,
    AgentQuestion,
    UserAnswer
}

public enum HistoryMetricProvenance
{
    Observed,
    EstimatedAfterCompression,
}

public sealed record SessionMessage(
    string MessageId,
    string UserId,
    string Content,
    ChannelKind Channel,
    DateTimeOffset Timestamp,
    string? RunId = null,
    SessionMessageRole Role = SessionMessageRole.Assistant,
    SessionMessageKind Kind = SessionMessageKind.Assistant,
    IReadOnlyList<MessageAttachment>? Attachments = null,
    long? SequenceId = null,
    int? ChatHistoryInputTokens = null,
    int? ChatHistoryInputTokenWarningThreshold = null,
    bool WarnForChatHistorySize = false,
    DateTimeOffset? ChatHistoryInputTokensObservedAt = null,
    HistoryMetricProvenance ChatHistoryInputTokensProvenance = HistoryMetricProvenance.Observed
,
    string? ChatSessionId = null);

public sealed record SessionHistoryMetricsUpdate(
    string UserId,
    ChannelKind Channel,
    int InputTokens,
    int WarningThreshold,
    bool WarnForChatHistorySize,
    DateTimeOffset ObservedAt,
    string? RunId = null,
    string? AgentDisplayName = null,
    HistoryMetricProvenance Provenance = HistoryMetricProvenance.Observed,
    bool CreateWarningNotification = true
,
    string? ChatSessionId = null);
