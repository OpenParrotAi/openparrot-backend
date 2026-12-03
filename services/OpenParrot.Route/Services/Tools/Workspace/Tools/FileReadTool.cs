using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Workspace;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Workspace.Tools;

public sealed class FileReadTool : IBuiltinTool
{
    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly IWorkflowArtifactStore _artifactStore;

    public FileReadTool(IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
    {
        _workspaceGuard = workspaceGuard;
        _artifactStore = artifactStore;
    }

    public string Name => "file_read";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var requestedPath = args.GetStringOrDefault("path");
        _workspaceGuard.EnsureReadableWorkspacePath(requestedPath);
        var path = _workspaceGuard.ResolveWorkspacePath(requestedPath);
        var relativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requestedPath, allowRoot: true);
        try
        {
            _artifactStore.EnsureWorkflowReadAllowed(context.WorkflowArtifactPlanId, context.WorkflowArtifactNodeId, path);
        }
        catch (WorkflowArtifactReadDeniedException)
        {
            return WorkflowReadDeniedResult.Serialize(new Dictionary<string, object?>
            {
                ["path"] = requestedPath,
                ["content"] = string.Empty,
                ["length"] = 0
            });
        }

        using var workspace = _workspaceGuard.OpenWorkspace();
        if (!workspace.TryGetEntry(relativePath, out var entry, allowRoot: true))
        {
            throw new ToolUsageException(
                "file_unavailable",
                ToolExecutionFailureKind.InvalidResource,
                "The requested file is unavailable.",
                argumentPath: "path",
                recoveryHint: "Use folder_view or file_glob to discover an available file path.");
        }

        if (entry!.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory)
        {
            return WorkspaceToolHelpers.SerializeDirectoryListing(
                workspace,
                relativePath,
                path,
                requestedPath,
                "file_read received a directory path. Prefer folder_view for directory inspection and use file_read only for a specific child file when you need file contents.");
        }

        var content = await workspace.ReadAllTextAsync(relativePath, cancellationToken);

        return JsonSerializer.Serialize(new
        {
            path,
            content,
            length = content.Length
        });
    }
}
