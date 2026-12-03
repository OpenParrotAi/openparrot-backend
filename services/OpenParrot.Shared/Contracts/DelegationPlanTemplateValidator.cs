namespace OpenParrot.Shared.Contracts;

/// <summary>
/// Validates invariants required before a delegation-plan template is stored.
/// </summary>
public static class DelegationPlanTemplateValidator
{
    public const string MissingFinalNodeError = "Select at least one output node.";
    public const string UnknownFinalNodeError = "finalNodeId must reference a node in the workflow.";
    public const string EmptyOutputNodesError = "outputNodeIds must contain at least one node when supplied.";
    public const string UnknownOutputNodeError = "Every outputNodeIds entry must reference a node in the workflow.";
    public const string DuplicateOutputNodeError = "outputNodeIds must not contain duplicates.";
    public const string ConflictingOutputNodesError = "finalNodeId and outputNodeIds describe different output selections.";

    public sealed record OutputNodeResolution(IReadOnlyList<string> OutputNodeIds, string? Error)
    {
        public bool IsValid => Error is null;
    }

    public static OutputNodeResolution ResolveOutputNodes(
        string? finalNodeId,
        IReadOnlyList<string>? outputNodeIds,
        IReadOnlyList<DelegationPlanNodeSubmission>? nodes)
    {
        var availableNodes = nodes ?? [];
        var nodeIds = availableNodes.Select(node => node.NodeId).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<string> selected;

        if (outputNodeIds is not null)
        {
            if (outputNodeIds.Count == 0)
            {
                return new([], EmptyOutputNodesError);
            }

            if (outputNodeIds.Count != outputNodeIds.Distinct(StringComparer.Ordinal).Count())
            {
                return new([], DuplicateOutputNodeError);
            }

            if (outputNodeIds.Any(nodeId => !nodeIds.Contains(nodeId)))
            {
                return new([], UnknownOutputNodeError);
            }

            if (!string.IsNullOrWhiteSpace(finalNodeId)
                && (outputNodeIds.Count != 1 || !string.Equals(outputNodeIds[0], finalNodeId, StringComparison.Ordinal)))
            {
                return new([], ConflictingOutputNodesError);
            }

            var selectedSet = outputNodeIds.ToHashSet(StringComparer.Ordinal);
            selected = availableNodes.Where(node => selectedSet.Contains(node.NodeId)).Select(node => node.NodeId).ToList();
        }
        else if (!string.IsNullOrWhiteSpace(finalNodeId))
        {
            if (!nodeIds.Contains(finalNodeId))
            {
                return new([], UnknownFinalNodeError);
            }
            selected = [finalNodeId];
        }
        else
        {
            var dependedOn = availableNodes
                .SelectMany(node => node.DependsOn ?? [])
                .ToHashSet(StringComparer.Ordinal);
            selected = availableNodes
                .Where(node => !dependedOn.Contains(node.NodeId))
                .Select(node => node.NodeId)
                .ToList();
        }

        return selected.Count == 0
            ? new([], MissingFinalNodeError)
            : new(selected, null);
    }

    public static string? GetFinalNodeValidationError(
        string? finalNodeId,
        IReadOnlyList<DelegationPlanNodeSubmission>? nodes)
        => ResolveOutputNodes(finalNodeId, null, nodes).Error;

    /// <summary>
    /// Validates that every node target is a member of the owning agent's delegation
    /// allowlist and that no node delegates back to the owning agent. Returns a
    /// human-readable error for the first violation; otherwise <c>null</c>.
    /// </summary>
    public static string? GetNodeTargetValidationError(
        string ownerAgentId,
        IReadOnlyList<DelegationPlanNodeSubmission>? nodes,
        IReadOnlyList<string> delegationAllowlist)
    {
        foreach (var node in nodes ?? [])
        {
            if (string.Equals(node.TargetAgentId, ownerAgentId, StringComparison.OrdinalIgnoreCase))
            {
                return $"Node '{node.NodeId}' targets the owning agent '{ownerAgentId}'. Self-delegation is not allowed.";
            }

            if (!delegationAllowlist.Contains(node.TargetAgentId, StringComparer.OrdinalIgnoreCase))
            {
                return $"Target agent '{node.TargetAgentId}' for node '{node.NodeId}' is not in the delegation allowlist.";
            }
        }

        return null;
    }
}
