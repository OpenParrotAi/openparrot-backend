using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services.Tools.Contracts;

public sealed record ToolExecutionRequest(
    string AgentId,
    ChannelKind Channel,
    string RunId,
    string ToolCallId,
    string ToolName,
    string ArgumentsJson,
    string? UserId = null,
    string? WorkflowPlanId = null,
    string? WorkflowNodeId = null,
    string? CorrelationId = null,
    string? JobId = null,
    string? DelegationOwnerAgentId = null,
    string? RequestMessage = null,
    bool SuppressUserVisibleOutput = false,
    bool LoadConversationHistory = true,
    string? WorkflowArtifactPlanId = null,
    string? WorkflowArtifactNodeId = null,
    string? ChatSessionId = null
);
