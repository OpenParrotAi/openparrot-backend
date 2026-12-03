using System.Text;
using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Workspace;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Workspace.Tools;

public sealed class FileWriteTool : IBuiltinTool
{
    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly IWorkflowArtifactStore _artifactStore;

    public FileWriteTool(IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
    {
        _workspaceGuard = workspaceGuard;
        _artifactStore = artifactStore;
    }

    public string Name => "file_write";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var requestedPath = args.GetStringOrDefault("path");
        var content = args.GetStringOrDefault("content") ?? string.Empty;
        _workspaceGuard.EnsureWritableWorkspacePath(context.AgentId, requestedPath);

        var path = _workspaceGuard.ResolveWorkspacePath(requestedPath);
        var relativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requestedPath);
        _artifactStore.EnsureWorkflowWriteAllowed(context.WorkflowArtifactPlanId, context.WorkflowArtifactNodeId, path);
        using var workspace = _workspaceGuard.OpenWorkspace();
        var existed = workspace.TryGetEntry(relativePath, out _);
        await workspace.WriteAllTextAsync(relativePath, content, overwrite: true, cancellationToken: cancellationToken);

        return JsonSerializer.Serialize(new
        {
            path,
            existed,
            bytesWritten = Encoding.UTF8.GetByteCount(content),
            length = content.Length
        });
    }
}
