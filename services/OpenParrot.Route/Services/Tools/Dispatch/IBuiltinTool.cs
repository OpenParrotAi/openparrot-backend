namespace OpenParrot.Route.Services.Tools.Dispatch;

/// <summary>
/// Context passed to every built-in tool implementation. Captures the per-call
/// identity fields that the tool needs (agent, user, channel, run, tool call id,
/// resolved agent config) plus the parsed JSON arguments. The dispatcher in
/// PR 12 will evolve this into a fuller record; the shape is locked here so
/// tool classes can be written against it today.
/// </summary>
public sealed record ToolContext(
    string AgentId,
    string? UserId,
    OpenParrot.Shared.Contracts.ChannelKind Channel,
    string RunId,
    string ToolCallId,
    OpenParrot.Route.Services.AgentRuntimeConfig AgentConfig,
    OpenParrot.Shared.Llm.ToolDefinition Tool,
    string ArgumentsJson,
    string SessionBaseUrl,
    string ConnectBaseUrl,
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
    string? ChatSessionId = null);

/// <summary>
/// Minimal per-tool contract used by the dispatcher. PR 12 will subsume this
/// under the final <c>IBuiltinTool</c> shape (it currently has the same two
/// members — the eventual interface will keep this exact signature).
/// </summary>
public interface IBuiltinTool
{
    string Name { get; }

    Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken);
}
