using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Workspace;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Workspace.Tools;

public sealed class FolderDeleteTool : IBuiltinTool
{
    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly IWorkflowArtifactStore _artifactStore;

    public FolderDeleteTool(IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
    {
        _workspaceGuard = workspaceGuard;
        _artifactStore = artifactStore;
    }

    public string Name => "folder_delete";

    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var requestedPath = args.GetStringOrDefault("path");
        _workspaceGuard.EnsureWritableWorkspacePath(context.AgentId, requestedPath);

        var path = _workspaceGuard.ResolveWorkspacePath(requestedPath);
        var relativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requestedPath);
        _artifactStore.EnsureWorkflowWriteAllowed(context.WorkflowArtifactPlanId, context.WorkflowArtifactNodeId, path);
        _workspaceGuard.EnsurePathDoesNotTargetWorkspaceRoot(path);
        using var workspace = _workspaceGuard.OpenWorkspace();
        if (!workspace.TryGetEntry(relativePath, out var entry) || entry!.Kind != OpenParrot.Shared.Filesystem.RootedEntryKind.Directory)
        {
            throw new ToolUsageException("directory_unavailable", ToolExecutionFailureKind.InvalidResource, "The requested directory is unavailable.", "path", "Use folder_view to discover an available directory.");
        }

        workspace.Delete(relativePath, recursive: true);

        return Task.FromResult(JsonSerializer.Serialize(new
        {
            path,
            deleted = true
        }));
    }
}
