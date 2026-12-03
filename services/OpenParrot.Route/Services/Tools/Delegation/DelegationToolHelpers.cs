using System.Net;
using System.Text;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Services.Tools.Delegation;

/// <summary>
/// Shared static helpers for the agent-delegation tool family:
/// policy checks, plan-exists verification, status polling. Replaces the
/// private static helpers previously embedded in <c>ToolExecutor</c>:
/// <c>EnsureDelegationAllowed / EnsureTargetAgentExistsAsync /
/// WaitForDelegationStatusAsync / ShouldContinueDelegationPolling /
/// BuildUserPromptSnapshot</c>.
/// </summary>
internal static class DelegationToolHelpers
{
    public static void EnsureDelegationAllowed(string agentId, string targetAgentId, AgentRuntimeConfig agentConfig)
    {
        if (string.IsNullOrWhiteSpace(targetAgentId))
        {
            throw new InvalidOperationException("targetAgentId is required.");
        }

        if (string.Equals(targetAgentId, agentId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Self-delegation is not allowed.");
        }

        if (!agentConfig.DelegationAllowlist.Contains(targetAgentId, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Target agent '{targetAgentId}' is not in the delegation allowlist.");
        }
    }

    public static async Task EnsureTargetAgentExistsAsync(string targetAgentId, HttpClient client, IConfiguration config, CancellationToken cancellationToken)
    {
        var connectBaseUrl = config["OpenParrot:ConnectBaseUrl"] ?? "http://localhost:5091";
        using var response = await client.GetAsync(
            $"{connectBaseUrl.TrimEnd('/')}/api/agents/{Uri.EscapeDataString(targetAgentId)}",
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException($"Target agent '{targetAgentId}' does not exist.");
        }

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Target agent lookup failed: {details}");
        }
    }

    public static async Task<AgentDelegationStatusDocument> WaitForDelegationStatusAsync(
        IDelegationStatusResolver delegationStatusResolver,
        string delegationId,
        CancellationToken cancellationToken)
    {
        const int maxWaitMs = 5000;
        const int pollIntervalMs = 250;

        var startedAt = DateTimeOffset.UtcNow;
        AgentDelegationStatusDocument? lastStatus = null;

        while (true)
        {
            lastStatus = await delegationStatusResolver.ResolveAsync(delegationId, cancellationToken);
            if (!ShouldContinueDelegationPolling(lastStatus))
            {
                return lastStatus;
            }

            var elapsedMs = (DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
            var remainingMs = maxWaitMs - elapsedMs;
            if (remainingMs <= 0)
            {
                return lastStatus;
            }

            await Task.Delay((int)Math.Min(pollIntervalMs, remainingMs), cancellationToken);
        }
    }

    public static bool ShouldContinueDelegationPolling(AgentDelegationStatusDocument status)
    {
        if (!string.IsNullOrWhiteSpace(status.FinalText) || !string.IsNullOrWhiteSpace(status.FailureReason))
        {
            return false;
        }

        return string.Equals(status.Status, "queued", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status.Status, "running", StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildUserPromptSnapshot(DelegationPlanSubmission submission)
    {
        var sb = new StringBuilder();
        foreach (var node in submission.Nodes)
        {
            sb.Append("- ").Append(node.NodeId).Append(": ").AppendLine(node.Task);
        }
        return sb.ToString();
    }
}
