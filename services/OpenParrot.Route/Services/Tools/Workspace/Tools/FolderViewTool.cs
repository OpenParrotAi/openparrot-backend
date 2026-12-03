using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Workspace;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Workspace.Tools;

public sealed class FolderViewTool : IBuiltinTool
{
    private readonly IConfiguration _config;
    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly IWorkflowArtifactStore _artifactStore;

    public FolderViewTool(IConfiguration config, IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
    {
        _config = config;
        _workspaceGuard = workspaceGuard;
        _artifactStore = artifactStore;
    }

    public string Name => "folder_view";

    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var requestedPath = args.GetStringOrDefault("path");
        var path = _workspaceGuard.ResolveWorkspacePath(requestedPath);
        var relativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requestedPath, allowRoot: true);
        try
        {
            _artifactStore.EnsureWorkflowReadAllowed(context.WorkflowArtifactPlanId, context.WorkflowArtifactNodeId, path);
        }
        catch (WorkflowArtifactReadDeniedException)
        {
            return Task.FromResult(WorkflowReadDeniedResult.Serialize(new Dictionary<string, object?>
            {
                ["path"] = requestedPath,
                ["entries"] = Array.Empty<object>(),
                ["count"] = 0
            }));
        }
        using var workspace = _workspaceGuard.OpenWorkspace();
        if (!workspace.TryGetEntry(relativePath, out var entry, allowRoot: true)
            || entry!.Kind != OpenParrot.Shared.Filesystem.RootedEntryKind.Directory)
        {
            throw new ToolUsageException(
                "directory_unavailable",
                ToolExecutionFailureKind.InvalidResource,
                "The requested directory is unavailable.",
                argumentPath: "path",
                recoveryHint: "Use '.' to inspect the workspace root, then choose one of the returned directories.");
        }

        return Task.FromResult(WorkspaceToolHelpers.SerializeDirectoryListing(workspace, relativePath, path, path, note: null));
    }
}
