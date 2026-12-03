using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Workspace;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Workspace.Tools;

public sealed class FolderCreateTool : IBuiltinTool
{
    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly IWorkflowArtifactStore _artifactStore;

    public FolderCreateTool(IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
    {
        _workspaceGuard = workspaceGuard;
        _artifactStore = artifactStore;
    }

    public string Name => "folder_create";

    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var requestedPath = args.GetStringOrDefault("path");
        _workspaceGuard.EnsureWritableWorkspacePath(context.AgentId, requestedPath);

        var path = _workspaceGuard.ResolveWorkspacePath(requestedPath);
        var relativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requestedPath);
        _artifactStore.EnsureWorkflowWriteAllowed(context.WorkflowArtifactPlanId, context.WorkflowArtifactNodeId, path, allowOutputRoot: true);
        _workspaceGuard.EnsurePathDoesNotTargetWorkspaceRoot(path);
        using var workspace = _workspaceGuard.OpenWorkspace();
        var existed = workspace.TryGetEntry(relativePath, out var entry);
        if (entry?.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.File)
        {
            throw new ToolUsageException("destination_unavailable", ToolExecutionFailureKind.Conflict, "The requested destination is unavailable.", "path", "Choose another directory path.");
        }

        if (!existed) workspace.CreateDirectory(relativePath);

        return Task.FromResult(JsonSerializer.Serialize(new
        {
            path,
            existed,
            created = !existed
        }));
    }
}
