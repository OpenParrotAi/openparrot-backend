using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Tools.Search;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Search;

/// <summary>
/// Owns the <c>file_glob</c> tool implementation. Lists workspace-relative paths that match
/// a glob pattern (with '**' recursion) inside the configured agent workspace. Optionally
/// includes discovered directories alongside the matching files.
/// </summary>
public sealed class FileGlobTool : IBuiltinTool
{
    private const int DefaultMaxResults = 1000;
    private const int HardCapMaxResults = 10000;

    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly FileSearchService _search;
    private readonly IWorkflowArtifactStore _artifactStore;

    public FileGlobTool(IConfiguration config, IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
        : this(config, workspaceGuard, artifactStore, new FileSearchService(config))
    {
    }

    public FileGlobTool(IConfiguration config, IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore, FileSearchService search)
    {
        _workspaceGuard = workspaceGuard;
        _search = search;
        _artifactStore = artifactStore;
    }

    public string Name => "file_glob";

    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);

        var pattern = args.GetRequiredString("pattern");
        var requestedPath = args.GetStringOrDefault("path");
        var includeDirectories = args.GetBoolOrDefault("includeDirectories", false);
        var maxResults = Math.Clamp(args.GetIntOrDefault("maxResults", DefaultMaxResults), 1, HardCapMaxResults);

        var resolvedPath = _workspaceGuard.ResolveWorkspacePath(string.IsNullOrWhiteSpace(requestedPath) ? "." : requestedPath);
        var relativePath = _workspaceGuard.ResolveWorkspaceRelativePath(string.IsNullOrWhiteSpace(requestedPath) ? "." : requestedPath, allowRoot: true);
        try
        {
            _artifactStore.EnsureWorkflowReadAllowed(context.WorkflowArtifactPlanId, context.WorkflowArtifactNodeId, resolvedPath);
        }
        catch (WorkflowArtifactReadDeniedException)
        {
            return Task.FromResult(WorkflowReadDeniedResult.Serialize(new Dictionary<string, object?>
            {
                ["path"] = requestedPath,
                ["pattern"] = pattern,
                ["includeDirectories"] = includeDirectories,
                ["results"] = Array.Empty<object>(),
                ["count"] = 0,
                ["truncated"] = false
            }));
        }
        using var workspace = _workspaceGuard.OpenWorkspace();
        var result = _search.Glob(
            workspace,
            relativePath,
            candidate => _workspaceGuard.DescribeSettingsBackedFileReadViolation(candidate) is not null,
            pattern,
            includeDirectories,
            maxResults,
            cancellationToken);

        return Task.FromResult(JsonSerializer.Serialize(new
        {
            path = requestedPath,
            pattern,
            includeDirectories,
            results = result.Results.Select(item => new
            {
                path = item.Path,
                type = item.Type
            }),
            count = result.Results.Count,
            truncated = result.Truncated
        }));
    }

    private HashSet<string> LoadSkipDirectories()
        => _search.LoadSkipDirectories();
}
