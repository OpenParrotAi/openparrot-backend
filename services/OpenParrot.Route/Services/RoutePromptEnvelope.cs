using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

internal enum RoutePromptKind
{
    Standard,
    WorkflowNode,
    WorkflowResume,
    WorkflowRecovery,
    QuestionAnswered,
    QuestionSkipped,
    DelegationContinuation
}

/// <summary>
/// Identifies Route-generated model messages so the orchestrator can add the
/// matching policy to the real system prompt. These markers are behavioral
/// hints only; authorization must continue to use authenticated request state.
/// </summary>
internal static class RoutePromptEnvelope
{
    internal const string ContractVersion = "route-prompts/v2";
    private const string Prefix = "<<OPENPARROT_ROUTE_PROMPT:";
    private const string EndMarker = "<<END_OPENPARROT_ROUTE_PROMPT>>";

    internal static string Wrap(RoutePromptKind kind, string content) =>
        $"{Prefix}{ContractVersion}:{kind}>>\n{content.Trim()}\n{EndMarker}";

    internal static RoutePromptKind Resolve(AgentRequest request)
    {
        var planId = request.WorkflowArtifactPlanId ?? request.WorkflowPlanId;
        var nodeId = request.WorkflowArtifactNodeId ?? request.WorkflowNodeId;
        if (!string.IsNullOrWhiteSpace(planId))
        {
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                return RoutePromptKind.WorkflowResume;
            }

            return TryReadKind(request.Message, out var workflowKind) && workflowKind == RoutePromptKind.WorkflowRecovery
                ? RoutePromptKind.WorkflowRecovery
                : RoutePromptKind.WorkflowNode;
        }

        if (TryReadKind(request.Message, out var kind))
        {
            return kind;
        }

        return RoutePromptKind.Standard;
    }

    internal static bool TryReadKind(string? message, out RoutePromptKind kind)
    {
        kind = RoutePromptKind.Standard;
        if (string.IsNullOrWhiteSpace(message) || !message.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var lineEnd = message.IndexOf('\n');
        var header = lineEnd < 0 ? message : message[..lineEnd];
        var expectedPrefix = $"{Prefix}{ContractVersion}:";
        if (!header.StartsWith(expectedPrefix, StringComparison.Ordinal) || !header.EndsWith(">>", StringComparison.Ordinal))
        {
            return false;
        }

        var value = header[expectedPrefix.Length..^2];
        return Enum.TryParse(value, ignoreCase: false, out kind) && kind != RoutePromptKind.Standard;
    }

    internal static string ReadContent(string message)
    {
        if (!TryReadKind(message, out _))
        {
            return message;
        }

        var firstLineEnd = message.IndexOf('\n');
        var endIndex = message.LastIndexOf(EndMarker, StringComparison.Ordinal);
        return firstLineEnd >= 0 && endIndex > firstLineEnd
            ? message[(firstLineEnd + 1)..endIndex].Trim()
            : message;
    }
}
