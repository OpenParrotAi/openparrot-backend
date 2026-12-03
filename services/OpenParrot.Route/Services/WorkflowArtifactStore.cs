using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Filesystem;

namespace OpenParrot.Route.Services;

public sealed class WorkflowArtifactReadDeniedException(string message) : InvalidOperationException(message)
{
    public const string Reason = "outside_workflow_scope";
}

public sealed record WorkflowNodeArtifactPaths(
    string PlanId,
    string NodeId,
    string InputManifestRef,
    string InputManifestWorkspacePath,
    string ResultRef,
    string ResultWorkspacePath,
    string OutputDirectoryRef,
    string OutputDirectoryWorkspacePath,
    string? WorkflowResultInputRef = null,
    string? WorkflowResultInputWorkspacePath = null);

public sealed record WorkflowNodeArtifactSnapshot(
    string NodeId,
    string? Summary,
    string? Status,
    string? FailureReason,
    string? InputManifestRef,
    string? InputManifestWorkspacePath,
    string? ResultRef,
    string? ResultWorkspacePath,
    string? OutputDirectoryRef,
    string? OutputDirectoryWorkspacePath,
    IReadOnlyList<WorkflowArtifactDocument> Artifacts);

public sealed record WorkflowPlanArtifactSnapshot(
    string ManifestRef,
    string ManifestWorkspacePath,
    IReadOnlyList<WorkflowArtifactDocument> Artifacts,
    IReadOnlyDictionary<string, WorkflowNodeArtifactSnapshot> Nodes);

public sealed record WorkflowArtifactAccessScope(
    string ArtifactRoot,
    string PlanRoot,
    string? WritableOutputDirectory,
    IReadOnlyList<string> ReadOnlyPaths);

public interface IWorkflowArtifactStore
{
    Task ErasePlanAsync(string planId, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Workflow artifact erasure is unavailable.");
    WorkflowNodeArtifactPaths GetNodePaths(string planId, string nodeId);
    WorkflowPlanArtifactSnapshot GetPlanSnapshot(string planId);
    IReadOnlyList<string> GetPreparedOutputDirectories(string planId);
    WorkflowArtifactAccessScope GetAccessScope(string planId, string? nodeId);
    Task EnsurePlanInitializedAsync(DelegationPlanEntity plan, CancellationToken cancellationToken);
    Task PrepareNodeAsync(
        DelegationPlanEntity plan,
        DelegationNodeEntity node,
        IReadOnlyList<DelegationNodeEntity> dependencies,
        CancellationToken cancellationToken);
    Task RecordNodeResultAsync(
        DelegationPlanEntity plan,
        DelegationNodeEntity node,
        DelegationNodeStatus status,
        string? finalText,
        string? failureReason,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);
    void EnsureWorkflowReadAllowed(string? artifactPlanId, string? artifactNodeId, string fullPath);
    void EnsureWorkflowWriteAllowed(
        string? artifactPlanId,
        string? artifactNodeId,
        string fullPath,
        bool allowOutputRoot = false,
        string argumentPath = "path");
    Task<int> DeleteExpiredRunDirectoriesAsync(
        DateTimeOffset cutoff,
        IReadOnlyCollection<string> activePlanIds,
        IReadOnlyCollection<string> expiredTerminalPlanIds,
        CancellationToken cancellationToken);
}

public sealed class WorkflowArtifactStore(IWorkspacePathGuard workspaceGuard) : IWorkflowArtifactStore
{
    public async Task ErasePlanAsync(string planId, CancellationToken cancellationToken)
    {
        var gate = GetPlanLock(planId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var workspace = workspaceGuard.OpenWorkspace();
            workspace.CreateDirectory("data/route/workflow-erasure-tombstones");
            await workspace.WriteAllTextAsync(ErasureMarker(planId), "", overwrite: true, Encoding.UTF8, cancellationToken);
            if (workspace.TryGetEntry(GetPlanRelativePath(planId), out _)) workspace.Delete(GetPlanRelativePath(planId), recursive: true);
        }
        finally { gate.Release(); }
    }

    private static string ErasureMarker(string planId)
        => $"data/route/workflow-erasure-tombstones/{OpenParrot.Shared.Data.UserErasureFence.Hash(planId)}";

    private void RejectErasedPlan(string planId)
    {
        using var workspace = workspaceGuard.OpenWorkspace();
        if (workspace.TryGetEntry(ErasureMarker(planId), out _))
            throw new InvalidOperationException("Workflow artifacts have been permanently erased.");
    }
    private const int SummaryMaxLength = 2000;
    private const string RelativeRoot = "data/route/workflow-runs";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _planLocks = new(StringComparer.Ordinal);
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    public WorkflowNodeArtifactPaths GetNodePaths(string planId, string nodeId)
    {
        var nodeRoot = GetNodeRelativePath(planId, nodeId);
        var nodeLogicalRoot = GetNodeLogicalPath(nodeId);
        var outputRoot = $"{nodeRoot}/outputs";
        var outputLogicalRoot = $"{nodeLogicalRoot}/outputs";
        var workflowResultInput = ReadWorkflowResultInput(planId);
        return new WorkflowNodeArtifactPaths(
            PlanId: planId,
            NodeId: nodeId,
            InputManifestRef: BuildRef(planId, $"{nodeLogicalRoot}/input-manifest.json"),
            InputManifestWorkspacePath: $"{nodeRoot}/input-manifest.json",
            ResultRef: BuildRef(planId, $"{nodeLogicalRoot}/result.json"),
            ResultWorkspacePath: $"{nodeRoot}/result.json",
            OutputDirectoryRef: BuildRef(planId, outputLogicalRoot),
            OutputDirectoryWorkspacePath: outputRoot,
            WorkflowResultInputRef: workflowResultInput?.ResultRef,
            WorkflowResultInputWorkspacePath: workflowResultInput?.WorkspacePath);
    }

    public WorkflowPlanArtifactSnapshot GetPlanSnapshot(string planId)
    {
        var manifest = ReadManifest(planId);
        if (manifest is null)
        {
            return new WorkflowPlanArtifactSnapshot(
                BuildRef(planId, "manifest.json"),
                $"{GetPlanRelativePath(planId)}/manifest.json",
                [],
                new Dictionary<string, WorkflowNodeArtifactSnapshot>(StringComparer.Ordinal));
        }

        var nodes = manifest.Nodes
            .ToDictionary(
                node => node.NodeId,
                node => new WorkflowNodeArtifactSnapshot(
                    node.NodeId,
                    node.Summary,
                    node.Status,
                    node.FailureReason,
                    node.InputManifestRef,
                    node.InputManifestWorkspacePath,
                    node.ResultRef,
                    node.ResultWorkspacePath,
                    node.OutputDirectoryRef,
                    node.OutputDirectoryWorkspacePath,
                    node.Artifacts),
                StringComparer.Ordinal);

        return new WorkflowPlanArtifactSnapshot(
            manifest.ManifestRef,
            manifest.ManifestWorkspacePath,
            manifest.Artifacts,
            nodes);
    }

    public IReadOnlyList<string> GetPreparedOutputDirectories(string planId)
    {
        using var workspace = workspaceGuard.OpenWorkspace();
        var nodesRoot = $"{GetPlanRelativePath(planId)}/nodes";
        if (!workspace.TryGetEntry(nodesRoot, out var nodes) || nodes!.Kind != RootedEntryKind.Directory)
        {
            return [];
        }

        return workspace.Enumerate(nodesRoot)
            .Where(entry => entry.Kind == RootedEntryKind.Directory)
            .Select(entry => $"{entry.RelativePath}/outputs")
            .Where(path => workspace.TryGetEntry(path, out var output) && output!.Kind == RootedEntryKind.Directory)
            .Select(ResolveWorkspaceFullPath)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    public WorkflowArtifactAccessScope GetAccessScope(string planId, string? nodeId)
    {
        var artifactRoot = Path.TrimEndingDirectorySeparator(GetRootFullPath());
        var planRoot = Path.TrimEndingDirectorySeparator(GetPlanFullPath(planId));
        using var workspace = workspaceGuard.OpenWorkspace();
        if (!workspace.TryGetEntry($"{GetPlanRelativePath(planId)}/manifest.json", out var manifestEntry)
            || manifestEntry!.Kind != RootedEntryKind.File)
        {
            throw new InvalidOperationException($"Workflow artifact plan '{planId}' has not been prepared.");
        }

        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return new WorkflowArtifactAccessScope(artifactRoot, planRoot, null, [planRoot]);
        }

        var paths = GetNodePaths(planId, nodeId);
        var writableOutputDirectory = ResolveWorkspaceFullPath(paths.OutputDirectoryWorkspacePath);
        var manifest = ReadJson<WorkflowNodeInputManifestDocument>(workspace, GetNodeInputManifestRelativePath(planId, nodeId));
        if (manifest is null
            || !workspace.TryGetEntry(paths.OutputDirectoryWorkspacePath, out var outputEntry)
            || outputEntry!.Kind != RootedEntryKind.Directory)
        {
            throw new InvalidOperationException($"Workflow artifact node '{nodeId}' in plan '{planId}' has not been prepared.");
        }

        var readOnlyPaths = new List<string>
        {
            ResolveWorkspaceFullPath(paths.InputManifestWorkspacePath)
        };
        foreach (var dependency in manifest.Dependencies)
        {
            readOnlyPaths.Add(ResolveWorkspaceFullPath(dependency.ResultWorkspacePath));
            readOnlyPaths.Add(ResolveWorkspaceFullPath(dependency.OutputDirectoryWorkspacePath));
        }
        if (manifest.WorkflowResultInput is not null)
        {
            readOnlyPaths.Add(ResolveWorkspaceFullPath(manifest.WorkflowResultInput.WorkspacePath));
        }

        return new WorkflowArtifactAccessScope(
            artifactRoot,
            planRoot,
            writableOutputDirectory,
            readOnlyPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public async Task EnsurePlanInitializedAsync(DelegationPlanEntity plan, CancellationToken cancellationToken)
    {
        var gate = GetPlanLock(plan.PlanId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            RejectErasedPlan(plan.PlanId);
            using var workspace = workspaceGuard.OpenWorkspace();
            workspace.CreateDirectory(GetPlanRelativePath(plan.PlanId));
            await RebuildManifestAsync(plan.PlanId, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task PrepareNodeAsync(
        DelegationPlanEntity plan,
        DelegationNodeEntity node,
        IReadOnlyList<DelegationNodeEntity> dependencies,
        CancellationToken cancellationToken)
    {
        var gate = GetPlanLock(plan.PlanId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            RejectErasedPlan(plan.PlanId);
            var paths = GetNodePaths(plan.PlanId, node.NodeId);
            using var workspace = workspaceGuard.OpenWorkspace();
            workspace.CreateDirectory(GetNodeOutputRelativePath(plan.PlanId, node.NodeId));

            var dependencyDocuments = dependencies.Select(dep =>
            {
                var snapshot = GetNodeSnapshotFromDisk(plan.PlanId, dep.NodeId);
                var depPaths = GetNodePaths(plan.PlanId, dep.NodeId);
                return new WorkflowNodeInputDependencyDocument(
                    NodeId: dep.NodeId,
                    TargetAgentId: dep.TargetAgentId,
                    Status: dep.Status,
                    Summary: snapshot?.Summary ?? Summarize(dep.FinalText),
                    FailureReason: dep.FailureReason,
                    ResultRef: snapshot?.ResultRef ?? depPaths.ResultRef,
                    ResultWorkspacePath: snapshot?.ResultWorkspacePath ?? depPaths.ResultWorkspacePath,
                    OutputDirectoryRef: snapshot?.OutputDirectoryRef ?? depPaths.OutputDirectoryRef,
                    OutputDirectoryWorkspacePath: snapshot?.OutputDirectoryWorkspacePath ?? depPaths.OutputDirectoryWorkspacePath,
                    Artifacts: snapshot?.Artifacts ?? []);
            }).ToArray();

            var inputManifest = new WorkflowNodeInputManifestDocument(
                PlanId: plan.PlanId,
                NodeId: node.NodeId,
                TargetAgentId: node.TargetAgentId,
                Task: node.Task,
                CreatedAt: DateTimeOffset.UtcNow,
                Dependencies: dependencyDocuments,
                WorkflowResultInput: ReadWorkflowResultInput(plan.PlanId));

            await WriteJsonAsync(workspace, GetNodeInputManifestRelativePath(plan.PlanId, node.NodeId), inputManifest, cancellationToken);
            await RebuildManifestAsync(plan.PlanId, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RecordNodeResultAsync(
        DelegationPlanEntity plan,
        DelegationNodeEntity node,
        DelegationNodeStatus status,
        string? finalText,
        string? failureReason,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        var gate = GetPlanLock(plan.PlanId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            RejectErasedPlan(plan.PlanId);
            using var workspace = workspaceGuard.OpenWorkspace();
            workspace.CreateDirectory(GetNodeOutputRelativePath(plan.PlanId, node.NodeId));
            await CaptureFinalTextArtifactAsync(workspace, plan.PlanId, node.NodeId, finalText, cancellationToken);
            var artifacts = BuildArtifacts(workspace, plan.PlanId, node.NodeId);
            var paths = GetNodePaths(plan.PlanId, node.NodeId);
            var result = new WorkflowNodeResultDocument(
                PlanId: plan.PlanId,
                NodeId: node.NodeId,
                TargetAgentId: node.TargetAgentId,
                Status: status.ToString(),
                Summary: Summarize(finalText),
                FailureReason: failureReason,
                CompletedAt: completedAt,
                InputManifestRef: paths.InputManifestRef,
                InputManifestWorkspacePath: paths.InputManifestWorkspacePath,
                ResultRef: paths.ResultRef,
                ResultWorkspacePath: paths.ResultWorkspacePath,
                OutputDirectoryRef: paths.OutputDirectoryRef,
                OutputDirectoryWorkspacePath: paths.OutputDirectoryWorkspacePath,
                Artifacts: artifacts);

            await WriteJsonAsync(workspace, GetNodeResultRelativePath(plan.PlanId, node.NodeId), result, cancellationToken);
            await RebuildManifestAsync(plan.PlanId, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public void EnsureWorkflowReadAllowed(string? artifactPlanId, string? artifactNodeId, string fullPath)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        var artifactRoot = Path.TrimEndingDirectorySeparator(GetRootFullPath());
        if (!IsSameOrInside(normalized, artifactRoot))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(artifactPlanId))
        {
            throw new WorkflowArtifactReadDeniedException("Workflow artifact paths are Route-owned and inaccessible to non-participants.");
        }

        var scope = GetAccessScope(artifactPlanId, artifactNodeId);
        if (string.IsNullOrWhiteSpace(artifactNodeId))
        {
            if (IsSameOrInside(normalized, scope.PlanRoot))
            {
                return;
            }

            throw new WorkflowArtifactReadDeniedException($"Workflow resume runs may read only artifacts from plan '{artifactPlanId}'.");
        }

        if (scope.WritableOutputDirectory is not null && IsSameOrInside(normalized, scope.WritableOutputDirectory))
        {
            return;
        }

        foreach (var allowedPath in scope.ReadOnlyPaths)
        {
            if (IsSameOrInside(normalized, allowedPath))
            {
                return;
            }
        }

        throw new WorkflowArtifactReadDeniedException(
            $"Workflow node '{artifactNodeId}' in plan '{artifactPlanId}' may read only its input manifest and outputs plus direct predecessor results and outputs.");
    }

    public void EnsureWorkflowWriteAllowed(
        string? artifactPlanId,
        string? artifactNodeId,
        string fullPath,
        bool allowOutputRoot = false,
        string argumentPath = "path")
    {
        if (!string.IsNullOrWhiteSpace(artifactPlanId)) RejectErasedPlan(artifactPlanId);
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        if (string.IsNullOrWhiteSpace(artifactPlanId))
        {
            var artifactRoot = Path.TrimEndingDirectorySeparator(GetRootFullPath());
            if (IsSameOrInside(normalized, artifactRoot))
            {
                throw new ToolTerminalException(
                    "workflow_artifact_write_forbidden",
                    ToolExecutionFailureKind.PolicyDenied,
                    "Workflow artifacts can be changed only by an active workflow node.");
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(artifactNodeId))
        {
            throw new ToolTerminalException(
                "workflow_artifacts_read_only",
                ToolExecutionFailureKind.PolicyDenied,
                "This workflow continuation has read-only artifact access.");
        }

        var outputRoot = GetAccessScope(artifactPlanId, artifactNodeId).WritableOutputDirectory!;
        var isOutputRoot = string.Equals(normalized, outputRoot, PathComparison);
        var isInsideOutputRoot = normalized.StartsWith(outputRoot + Path.DirectorySeparatorChar, PathComparison);
        if ((allowOutputRoot && isOutputRoot) || isInsideOutputRoot)
        {
            return;
        }

        throw new ToolUsageException(
            "outside_workflow_write_scope",
            ToolExecutionFailureKind.PolicyDenied,
            "The requested destination is outside this workflow node's writable output scope.",
            argumentPath,
            "Write only beneath the current node output directory provided in the workflow context, then retry the call.");
    }

    public async Task<int> DeleteExpiredRunDirectoriesAsync(
        DateTimeOffset cutoff,
        IReadOnlyCollection<string> activePlanIds,
        IReadOnlyCollection<string> expiredTerminalPlanIds,
        CancellationToken cancellationToken)
    {
        using var workspace = workspaceGuard.OpenWorkspace();
        if (!workspace.TryGetEntry(RelativeRoot, out var root) || root!.Kind != RootedEntryKind.Directory)
        {
            return 0;
        }

        var active = activePlanIds.Select(SanitizePathSegment).ToHashSet(StringComparer.Ordinal);
        var expired = expiredTerminalPlanIds.Select(SanitizePathSegment).ToHashSet(StringComparer.Ordinal);
        var deleted = 0;
        foreach (var directory in workspace.Enumerate(RelativeRoot).Where(entry => entry.Kind == RootedEntryKind.Directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = directory.Name;
            if (active.Contains(name))
            {
                continue;
            }

            var oldUntracked = directory.LastWriteTimeUtc < cutoff;
            if (!expired.Contains(name) && !oldUntracked)
            {
                continue;
            }

            try
            {
                workspace.Delete(directory.RelativePath, recursive: true);
                deleted++;
            }
            catch (RootedFileSystemException ex) when (ex.Failure is RootedFileSystemFailure.NotFound
                or RootedFileSystemFailure.Conflict or RootedFileSystemFailure.PolicyDenied)
            {
            }
        }

        await Task.CompletedTask;
        return deleted;
    }

    private async Task CaptureFinalTextArtifactAsync(
        IRootedFileSystemSession workspace,
        string planId,
        string nodeId,
        string? finalText,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(finalText))
        {
            return;
        }

        var path = $"{GetNodeOutputRelativePath(planId, nodeId)}/final-response.md";
        if (workspace.TryGetEntry(path, out _))
        {
            return;
        }

        try
        {
            await workspace.WriteAllTextAsync(path, finalText, overwrite: false, Encoding.UTF8, cancellationToken);
        }
        catch (RootedFileSystemException ex) when (ex.Failure == RootedFileSystemFailure.Conflict)
        {
            // A node-authored final response that appeared while the fallback was being
            // prepared remains authoritative.
        }
    }

    private async Task RebuildManifestAsync(string planId, CancellationToken cancellationToken)
    {
        using var workspace = workspaceGuard.OpenWorkspace();
        var planRoot = GetPlanRelativePath(planId);
        workspace.CreateDirectory(planRoot);

        var nodeResults = ReadNodeResults(workspace, planId);
        var artifacts = nodeResults.SelectMany(node => node.Artifacts).ToArray();
        var manifest = new WorkflowArtifactManifestDocument(
            PlanId: planId,
            ManifestRef: BuildRef(planId, "manifest.json"),
            ManifestWorkspacePath: $"{GetPlanRelativePath(planId)}/manifest.json",
            UpdatedAt: DateTimeOffset.UtcNow,
            Artifacts: artifacts,
            Nodes: nodeResults);

        await WriteJsonAsync(workspace, $"{planRoot}/manifest.json", manifest, cancellationToken);
    }

    private WorkflowArtifactManifestDocument? ReadManifest(string planId)
    {
        using var workspace = workspaceGuard.OpenWorkspace();
        return ReadJson<WorkflowArtifactManifestDocument>(workspace, $"{GetPlanRelativePath(planId)}/manifest.json");
    }

    private WorkflowResultInputDocument? ReadWorkflowResultInput(string planId)
    {
        using var workspace = workspaceGuard.OpenWorkspace();
        return ReadJson<WorkflowResultInputDocument>(workspace, $"{GetPlanRelativePath(planId)}/inputs/workflow-result.json");
    }

    private static IReadOnlyList<WorkflowNodeResultDocument> ReadNodeResults(IRootedFileSystemSession workspace, string planId)
    {
        var nodesRoot = $"{GetPlanRelativePath(planId)}/nodes";
        if (!workspace.TryGetEntry(nodesRoot, out var nodes) || nodes!.Kind != RootedEntryKind.Directory)
        {
            return [];
        }

        // Only Route's direct node metadata describes a node result. Workers may
        // also write result.json inside outputs, with an unrelated JSON schema.
        return workspace.Enumerate(nodesRoot)
            .Where(entry => entry.Kind == RootedEntryKind.Directory)
            .Select(entry => ReadJson<WorkflowNodeResultDocument>(workspace, $"{entry.RelativePath}/result.json"))
            .Where(result => result is not null)
            .Cast<WorkflowNodeResultDocument>()
            .OrderBy(result => result.NodeId, StringComparer.Ordinal)
            .ToArray();
    }

    private WorkflowNodeResultDocument? GetNodeSnapshotFromDisk(string planId, string nodeId)
    {
        using var workspace = workspaceGuard.OpenWorkspace();
        return ReadJson<WorkflowNodeResultDocument>(workspace, GetNodeResultRelativePath(planId, nodeId));
    }

    private static IReadOnlyList<WorkflowArtifactDocument> BuildArtifacts(
        IRootedFileSystemSession workspace,
        string planId,
        string nodeId)
    {
        var outputRoot = GetNodeOutputRelativePath(planId, nodeId);
        if (!workspace.TryGetEntry(outputRoot, out var output) || output!.Kind != RootedEntryKind.Directory)
        {
            return [];
        }

        return workspace.Enumerate(outputRoot, recursive: true)
            .Where(entry => entry.Kind == RootedEntryKind.File)
            .OrderBy(entry => entry.RelativePath, StringComparer.Ordinal)
            .Select(entry => BuildArtifact(workspace, planId, nodeId, outputRoot, entry))
            .ToArray();
    }

    private static WorkflowArtifactDocument BuildArtifact(
        IRootedFileSystemSession workspace,
        string planId,
        string nodeId,
        string outputRoot,
        RootedEntry file)
    {
        var relativeToOutput = file.RelativePath[(outputRoot.Length + 1)..];
        var relativePath = $"{GetNodeRelativePath(planId, nodeId)}/outputs/{relativeToOutput}";
        var logicalPath = $"{GetNodeLogicalPath(nodeId)}/outputs/{relativeToOutput}";
        return new WorkflowArtifactDocument(
            ArtifactId: $"{nodeId}/{relativeToOutput}",
            NodeId: nodeId,
            Name: file.Name,
            RelativePath: relativePath,
            Ref: BuildRef(planId, logicalPath),
            WorkspacePath: relativePath,
            MediaType: ResolveMediaType(file.Name),
            SizeBytes: file.Length ?? 0,
            Sha256: ComputeSha256(workspace, file.RelativePath),
            UpdatedAt: file.LastWriteTimeUtc);
    }

    private static string ResolveMediaType(string path)
        => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".json" => "application/json",
            ".md" or ".markdown" => "text/markdown",
            ".txt" or ".log" => "text/plain",
            ".csv" => "text/csv",
            ".html" or ".htm" => "text/html",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            _ => "application/octet-stream"
        };

    private static string ComputeSha256(IRootedFileSystemSession workspace, string relativePath)
    {
        using var stream = workspace.OpenRead(relativePath);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static Task WriteJsonAsync<T>(
        IRootedFileSystemSession workspace,
        string relativePath,
        T value,
        CancellationToken cancellationToken)
        => workspace.WriteAllTextAsync(
            relativePath,
            JsonSerializer.Serialize(value, JsonOptions),
            overwrite: true,
            Encoding.UTF8,
            cancellationToken);

    private static T? ReadJson<T>(IRootedFileSystemSession workspace, string relativePath)
    {
        if (!workspace.TryGetEntry(relativePath, out var entry) || entry!.Kind != RootedEntryKind.File)
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(workspace.ReadAllText(relativePath), JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
        catch (RootedFileSystemException ex) when (ex.Failure == RootedFileSystemFailure.NotFound)
        {
            return default;
        }
    }

    private string GetRootFullPath()
        => Path.Combine(GetWorkspaceRoot(), RelativeRoot.Replace('/', Path.DirectorySeparatorChar));

    private string GetPlanFullPath(string planId)
        => Path.Combine(GetRootFullPath(), SanitizePathSegment(planId));

    private string GetNodeOutputFullPath(string planId, string nodeId)
        => Path.Combine(GetPlanFullPath(planId), "nodes", SanitizePathSegment(nodeId), "outputs");

    private string GetNodeInputManifestFullPath(string planId, string nodeId)
        => Path.Combine(GetPlanFullPath(planId), "nodes", SanitizePathSegment(nodeId), "input-manifest.json");

    private string GetNodeResultFullPath(string planId, string nodeId)
        => Path.Combine(GetPlanFullPath(planId), "nodes", SanitizePathSegment(nodeId), "result.json");

    private static string GetPlanRelativePath(string planId)
        => $"{RelativeRoot}/{SanitizePathSegment(planId)}";

    private static string GetNodeRelativePath(string planId, string nodeId)
        => $"{GetPlanRelativePath(planId)}/nodes/{SanitizePathSegment(nodeId)}";

    private static string GetNodeOutputRelativePath(string planId, string nodeId)
        => $"{GetNodeRelativePath(planId, nodeId)}/outputs";

    private static string GetNodeInputManifestRelativePath(string planId, string nodeId)
        => $"{GetNodeRelativePath(planId, nodeId)}/input-manifest.json";

    private static string GetNodeResultRelativePath(string planId, string nodeId)
        => $"{GetNodeRelativePath(planId, nodeId)}/result.json";

    private static string GetNodeLogicalPath(string nodeId)
        => $"nodes/{SanitizePathSegment(nodeId)}";

    private string GetWorkspaceRoot()
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceGuard.ResolveWorkspaceRoot()));

    private string ResolveWorkspaceFullPath(string workspacePath)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(
            GetWorkspaceRoot(), workspacePath.Replace('/', Path.DirectorySeparatorChar))));

    private static bool IsSameOrInside(string path, string root)
        => string.Equals(path, root, PathComparison)
            || path.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);

    private SemaphoreSlim GetPlanLock(string planId)
        => _planLocks.GetOrAdd(SanitizePathSegment(planId), _ => new SemaphoreSlim(1, 1));

    private static string BuildRef(string planId, string relativePath)
        => $"workflow://{EscapeRefSegment(planId)}/{string.Join('/', relativePath.Split('/').Select(EscapeRefSegment))}";

    private static string EscapeRefSegment(string segment)
        => Uri.EscapeDataString(segment);

    internal static string Summarize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var normalized = text.Replace("\r\n", "\n").Trim();
        if (normalized.Length <= SummaryMaxLength)
        {
            return normalized;
        }

        return normalized[..SummaryMaxLength] + "\n[truncated; read artifacts for full output]";
    }

    internal static string SanitizePathSegment(string value)
    {
        var trimmed = value.Trim();
        var chars = trimmed.Select(ch =>
            char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'
                ? ch
                : '_').ToArray();
        var sanitized = new string(chars).Trim('.');
        if (sanitized.Length > 0 && sanitized is not "." and not "..")
        {
            return sanitized;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        return $"item-{hash[..12]}";
    }

    private sealed record WorkflowArtifactManifestDocument(
        string PlanId,
        string ManifestRef,
        string ManifestWorkspacePath,
        DateTimeOffset UpdatedAt,
        IReadOnlyList<WorkflowArtifactDocument> Artifacts,
        IReadOnlyList<WorkflowNodeResultDocument> Nodes);

    private sealed record WorkflowNodeInputManifestDocument(
        string PlanId,
        string NodeId,
        string TargetAgentId,
        string Task,
        DateTimeOffset CreatedAt,
        IReadOnlyList<WorkflowNodeInputDependencyDocument> Dependencies,
        WorkflowResultInputDocument? WorkflowResultInput = null);

    private sealed record WorkflowResultInputDocument(
        string SourcePlanId,
        string ResultRef,
        string WorkspacePath);

    private sealed record WorkflowNodeInputDependencyDocument(
        string NodeId,
        string TargetAgentId,
        string Status,
        string? Summary,
        string? FailureReason,
        string ResultRef,
        string ResultWorkspacePath,
        string OutputDirectoryRef,
        string OutputDirectoryWorkspacePath,
        IReadOnlyList<WorkflowArtifactDocument> Artifacts);

    private sealed record WorkflowNodeResultDocument(
        string PlanId,
        string NodeId,
        string TargetAgentId,
        string Status,
        string Summary,
        string? FailureReason,
        DateTimeOffset CompletedAt,
        string InputManifestRef,
        string InputManifestWorkspacePath,
        string ResultRef,
        string ResultWorkspacePath,
        string OutputDirectoryRef,
        string OutputDirectoryWorkspacePath,
        IReadOnlyList<WorkflowArtifactDocument> Artifacts);
}
