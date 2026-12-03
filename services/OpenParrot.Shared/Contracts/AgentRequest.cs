namespace OpenParrot.Shared.Contracts;

public enum ChannelKind
{
    Telegram,
    App,
    Web,
    Schedule,
    Email,
}

public enum AgentRequestPurpose
{
    Conversation,
    HistoryCompression,
}

public sealed record AgentRequest(
    string AgentId,
    string UserId,
    string Message,
    ChannelKind Channel,
    DateTimeOffset RequestedAt,
    string? JobId = null,
    string? CorrelationId = null,
    IReadOnlyList<MessageAttachment>? Attachments = null,
    bool SuppressUserVisibleOutput = false,
    bool PersistRequestMessageToSession = true,
    bool LoadConversationHistory = true,
    string? WorkflowPlanId = null,
    string? WorkflowNodeId = null,
    string? DelegationOwnerAgentId = null,
    StandaloneDelegationParentContext? DelegationParent = null,
    string? WorkflowArtifactPlanId = null,
    string? WorkflowArtifactNodeId = null,
    AgentRequestPurpose Purpose = AgentRequestPurpose.Conversation,
    string? HistoryCompressionOperationId = null
,
    string? ChatSessionId = null, string? ProjectParentRunId = null);

/// <summary>
/// Durable continuation metadata attached only to a standalone delegated child request. Route
/// persists this alongside the child enqueue so a slow child can resume the immediate delegator
/// after the original run releases its worker. Existing callers may omit the context.
/// </summary>
public sealed record StandaloneDelegationParentContext(
    string SourceAgentId,
    string SourceRunId,
    string SourceToolCallId,
    string SourceMessage,
    string? SourceCorrelationId = null,
    string? SourceJobId = null,
    string? SourceWorkflowPlanId = null,
    string? SourceWorkflowNodeId = null,
    bool SourceSuppressUserVisibleOutput = false,
    bool SourceLoadConversationHistory = true,
    string? SourceWorkflowArtifactPlanId = null,
    string? SourceWorkflowArtifactNodeId = null
,
    string? ChatSessionId = null);
