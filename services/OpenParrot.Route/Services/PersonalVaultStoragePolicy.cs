using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Services;

internal static class PersonalVaultStoragePolicy
{
    private static readonly HashSet<string> GenericTextWriteTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "file_write",
        "file_attach"
    };

    public static bool RequiresPersonalVault(ToolExecutionRequest request)
        => RequiresPersonalVault(
            request.UserId,
            request.WorkflowArtifactPlanId,
            request.WorkflowArtifactNodeId);

    public static bool RequiresPersonalVault(
        string? userId,
        string? workflowArtifactPlanId,
        string? workflowArtifactNodeId)
        => !string.IsNullOrWhiteSpace(userId)
            && (string.IsNullOrWhiteSpace(workflowArtifactPlanId)
                || string.IsNullOrWhiteSpace(workflowArtifactNodeId));

    public static bool IsGenericTextWriteTool(string toolName)
        => GenericTextWriteTools.Contains(toolName);

    public static bool IsPersonalVaultTool(string toolName)
        => toolName.StartsWith("vault_", StringComparison.OrdinalIgnoreCase);

    public static bool IsWorkflowArtifactNode(
        string? workflowArtifactPlanId,
        string? workflowArtifactNodeId)
        => !string.IsNullOrWhiteSpace(workflowArtifactPlanId)
            && !string.IsNullOrWhiteSpace(workflowArtifactNodeId);

    public static bool IsWorkflowArtifactNode(ToolExecutionRequest request)
        => IsWorkflowArtifactNode(
            request.WorkflowArtifactPlanId,
            request.WorkflowArtifactNodeId);

    public static IReadOnlyList<ToolDefinition> FilterModelTools(
        string? userId,
        string? workflowArtifactPlanId,
        string? workflowArtifactNodeId,
        IReadOnlyList<ToolDefinition> tools)
    {
        // Workflow workers exchange durable data only through their Route-owned artifact
        // scope. An allowlisted backoffice worker need not be assigned to the owner user and
        // therefore must not be offered that user's personal-vault tools.
        if (IsWorkflowArtifactNode(workflowArtifactPlanId, workflowArtifactNodeId))
        {
            return tools.Where(tool => !IsPersonalVaultTool(tool.Name)).ToArray();
        }

        if (!RequiresPersonalVault(userId, workflowArtifactPlanId, workflowArtifactNodeId))
        {
            return tools;
        }

        return tools.Where(tool => !IsGenericTextWriteTool(tool.Name)).ToArray();
    }
}
