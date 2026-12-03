namespace OpenParrot.Session.Data;

/// <summary>
/// Durable record of a <c>user_question</c> tool call. Created when the
/// question is asked (before the run blocks on it) so the question survives
/// Route restarts and has no implicit expiry: only an explicit resolution
/// (answered / dismissed / cancelled) moves <see cref="State"/> forward.
/// </summary>
public sealed class PendingQuestionEntity
{
    public long Id { get; set; }
    public string? ChatSessionId { get; set; }
    public string QuestionId { get; set; } = string.Empty;
    public string RunId { get; set; } = string.Empty;
    public string ToolCallId { get; set; } = string.Empty;
    public string AgentId { get; set; } = string.Empty;
    public string? OwnerAgentId { get; set; }
    public string? AskingAgentDisplayName { get; set; }
    public string UserId { get; set; } = string.Empty;
    public int Channel { get; set; }
    public string QuestionsJson { get; set; } = string.Empty;
    public int State { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SuspendedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public string? AnswersJson { get; set; }
    public string? CorrelationId { get; set; }
    public string? WorkflowPlanId { get; set; }
    public string? WorkflowNodeId { get; set; }
    public string? JobId { get; set; }
    public string? NotificationId { get; set; }
}
