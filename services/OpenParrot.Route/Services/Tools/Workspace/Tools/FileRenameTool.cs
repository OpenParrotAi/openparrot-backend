using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Workspace;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Workspace.Tools;

public sealed class FileRenameTool : IBuiltinTool
{
    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly IWorkflowArtifactStore _artifactStore;

    public FileRenameTool(IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
    {
        _workspaceGuard = workspaceGuard;
        _artifactStore = artifactStore;
    }

    public string Name => "file_rename";

    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var requestedPath = args.GetStringOrDefault("path");
        var requestedNewPath = args.GetStringOrDefault("newPath");
        _workspaceGuard.EnsureWritableWorkspacePath(context.AgentId, requestedPath);
        _workspaceGuard.EnsureWritableWorkspacePath(context.AgentId, requestedNewPath);

        var path = _workspaceGuard.ResolveWorkspacePath(requestedPath);
        var newPath = _workspaceGuard.ResolveWorkspacePath(requestedNewPath);
        var relativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requestedPath);
        var newRelativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requestedNewPath);
        _artifactStore.EnsureWorkflowWriteAllowed(context.WorkflowArtifactPlanId, context.WorkflowArtifactNodeId, path);
        _artifactStore.EnsureWorkflowWriteAllowed(
            context.WorkflowArtifactPlanId,
            context.WorkflowArtifactNodeId,
            newPath,
            argumentPath: "newPath");
        _workspaceGuard.EnsurePathDoesNotTargetWorkspaceRoot(path);
        _workspaceGuard.EnsurePathDoesNotTargetWorkspaceRoot(newPath);

        using var workspace = _workspaceGuard.OpenWorkspace();
        if (!workspace.TryGetEntry(relativePath, out var entry))
        {
            throw ResourceUnavailable("path");
        }

        if (entry!.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory)
        {
            throw new ToolUsageException("wrong_resource_type", ToolExecutionFailureKind.InvalidResource, "The requested source is not an available file.", "path");
        }

        if (workspace.TryGetEntry(newRelativePath, out _))
        {
            throw new ToolUsageException("destination_unavailable", ToolExecutionFailureKind.Conflict, "The requested destination is unavailable.", "newPath", "Choose another destination path.");
        }

        workspace.Move(relativePath, newRelativePath);

        return Task.FromResult(JsonSerializer.Serialize(new
        {
            path,
            newPath,
            renamed = true
        }));
    }

    private static ToolUsageException ResourceUnavailable(string argumentPath) => new(
        "file_unavailable",
        ToolExecutionFailureKind.InvalidResource,
        "The requested source file is unavailable.",
        argumentPath,
        "Use folder_view or file_glob to discover an available file path.");
}
