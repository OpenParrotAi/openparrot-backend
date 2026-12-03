namespace OpenParrot.Route.Services.Tools.Delegation;

/// <summary>
/// Run-control signal raised after a standalone child was queued durably but did not finish inside
/// the bounded inline window. The orchestrator parks the delegating run as WaitingForTool; the
/// standalone delegation coordinator later queues its continuation.
/// </summary>
public sealed class RunSuspendedForDelegationException(
    string delegationId,
    string targetAgentId,
    string toolCallId,
    string toolName) : Exception("Run suspended while waiting for standalone delegation completion.")
{
    public string DelegationId { get; } = delegationId;
    public string TargetAgentId { get; } = targetAgentId;
    public string ToolCallId { get; } = toolCallId;
    public string ToolName { get; } = toolName;
}
