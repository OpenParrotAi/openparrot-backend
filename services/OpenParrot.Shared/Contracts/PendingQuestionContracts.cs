namespace OpenParrot.Shared.Contracts;

/// <summary>
/// Lifecycle of a durable <c>user_question</c>. A question is created as
/// <see cref="Pending"/> and stays there indefinitely — there is no deadline.
/// Only an explicit resolution moves it forward: the user answers, skips
/// (<see cref="Dismissed"/>), or stops the waiting run (<see cref="Cancelled"/>).
/// <see cref="Superseded"/> is reserved for administrative cleanup.
/// </summary>
public enum PendingQuestionState
{
    Pending = 0,
    Answered = 1,
    Dismissed = 2,
    Cancelled = 3,
    Superseded = 4
}

/// <summary>
/// Durable record of a <c>user_question</c> tool call, persisted by Session at
/// question creation so the question survives Route restarts and outlives the
/// in-process interactive wait window.
/// </summary>
public sealed record PendingQuestionRecord(
    string QuestionId,
    string RunId,
    string ToolCallId,
    string AgentId,
    string UserId,
    ChannelKind Channel,
    IReadOnlyList<QuestionDescriptor> Questions,
    PendingQuestionState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SuspendedAt = null,
    DateTimeOffset? ResolvedAt = null,
    IReadOnlyList<UserQuestionAnswer>? Answers = null,
    string? CorrelationId = null,
    string? WorkflowPlanId = null,
    string? WorkflowNodeId = null,
    string? JobId = null,
    string? NotificationId = null,
    string? OwnerAgentId = null,
    string? AskingAgentDisplayName = null,
    string? ChatSessionId = null);

public sealed record PendingQuestionCreate(
    string QuestionId,
    string RunId,
    string ToolCallId,
    string AgentId,
    string UserId,
    ChannelKind Channel,
    IReadOnlyList<QuestionDescriptor> Questions,
    string? CorrelationId = null,
    string? WorkflowPlanId = null,
    string? WorkflowNodeId = null,
    string? JobId = null,
    string? OwnerAgentId = null,
    string? AskingAgentDisplayName = null,
    string? ChatSessionId = null);

/// <summary>
/// Conditional resolution request: Session applies the transition only while
/// the row is still <see cref="PendingQuestionState.Pending"/>; a lost race
/// surfaces as a conflict to the caller.
/// </summary>
public sealed record PendingQuestionResolveRequest(
    PendingQuestionState State,
    IReadOnlyList<UserQuestionAnswer>? Answers = null,
    string? ResolvedBy = null);

public sealed record PendingQuestionListResponse(
    [property: System.Text.Json.Serialization.JsonPropertyName("items")] IReadOnlyList<PendingQuestionRecord> Items,
    string? NextCursor = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<PendingQuestionRecord> Questions => Items;
}
