using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Workspace;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Workspace.Tools;

public sealed class FileDeleteTool : IBuiltinTool
{
    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly IWorkflowArtifactStore _artifactStore;

    public FileDeleteTool(IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
    {
        _workspaceGuard = workspaceGuard;
        _artifactStore = artifactStore;
    }

    public string Name => "file_delete";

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
        if (!workspace.TryGetEntry(relativePath, out var entry))
        {
            throw new ToolUsageException("file_unavailable", ToolExecutionFailureKind.InvalidResource, "The requested file is unavailable.", "path", "Use folder_view or file_glob to discover an available file path.");
        }
        if (entry!.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory)
        {
            throw new ToolUsageException("wrong_resource_type", ToolExecutionFailureKind.InvalidResource, "The requested path must reference a file, not a directory.", "path");
        }

        workspace.Delete(relativePath);

        return Task.FromResult(JsonSerializer.Serialize(new
        {
            path,
            deleted = true
        }));
    }
}
