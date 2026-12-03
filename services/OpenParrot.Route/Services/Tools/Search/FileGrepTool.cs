using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Tools.Search;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Search;

/// <summary>
/// Owns the <c>file_grep</c> tool implementation. Walks files inside the configured agent
/// workspace, applies configurable safety filters, and returns regex matches with
/// workspace-relative paths and 1-based line numbers.
/// </summary>
public sealed class FileGrepTool : IBuiltinTool
{
    private const string DefaultIncludePattern = "**/*";
    private const int DefaultMaxResults = 100;
    private const int HardCapMaxResults = 1000;

    internal static readonly string[] BuiltInSkipDirectories = FileSearchService.BuiltInSkipDirectories;

    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly FileSearchService _search;
    private readonly IWorkflowArtifactStore _artifactStore;

    public FileGrepTool(IConfiguration config, IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
        : this(config, workspaceGuard, artifactStore, new FileSearchService(config))
    {
    }

    public FileGrepTool(IConfiguration config, IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore, FileSearchService search)
    {
        _workspaceGuard = workspaceGuard;
        _search = search;
        _artifactStore = artifactStore;
    }

    public string Name => "file_grep";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);

        var pattern = args.GetRequiredString("pattern");
        var requestedPath = args.GetStringOrDefault("path");
        var includePattern = args.GetStringOrDefault("includePattern") ?? DefaultIncludePattern;
        var caseSensitive = args.GetBoolOrDefault("caseSensitive", false);
        var maxResults = Math.Clamp(args.GetIntOrDefault("maxResults", DefaultMaxResults), 1, HardCapMaxResults);

        var resolvedPath = _workspaceGuard.ResolveWorkspacePath(string.IsNullOrWhiteSpace(requestedPath) ? "." : requestedPath);
        var relativePath = _workspaceGuard.ResolveWorkspaceRelativePath(string.IsNullOrWhiteSpace(requestedPath) ? "." : requestedPath, allowRoot: true);
        try
        {
            _artifactStore.EnsureWorkflowReadAllowed(context.WorkflowArtifactPlanId, context.WorkflowArtifactNodeId, resolvedPath);
        }
        catch (WorkflowArtifactReadDeniedException)
        {
            return WorkflowReadDeniedResult.Serialize(new Dictionary<string, object?>
            {
                ["path"] = requestedPath,
                ["pattern"] = pattern,
                ["includePattern"] = includePattern,
                ["caseSensitive"] = caseSensitive,
                ["matches"] = Array.Empty<object>(),
                ["count"] = 0,
                ["truncated"] = false,
                ["scannedFiles"] = 0
            });
        }
        using var workspace = _workspaceGuard.OpenWorkspace();
        var result = await _search.GrepAsync(
            workspace,
            relativePath,
            candidate => _workspaceGuard.DescribeSettingsBackedFileReadViolation(candidate) is not null,
            pattern,
            includePattern,
            caseSensitive,
            maxResults,
            cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Serialize(new
        {
            path = requestedPath,
            pattern,
            includePattern,
            caseSensitive,
            matches = result.Matches.Select(match => new
            {
                path = match.Path,
                line = match.Line,
                column = match.Column,
                text = match.Text
            }),
            count = result.Matches.Count,
            truncated = result.Truncated,
            scannedFiles = result.ScannedFiles,
            skippedBinary = result.SkippedBinary,
            skippedTooLarge = result.SkippedTooLarge,
            skippedSymlinks = result.SkippedSymlinks,
            skippedDenied = result.SkippedDenied,
            skippedExcluded = result.SkippedExcluded,
            skippedUnreadable = result.SkippedUnreadable,
            maxFileBytes = result.MaxFileBytes
        });
    }

    internal HashSet<string> LoadSkipDirectories()
        => _search.LoadSkipDirectories();

    internal static bool HasSkippedSegment(string relativePath, HashSet<string> skipDirectories)
        => FileSearchService.HasSkippedSegment(relativePath, skipDirectories);
}
