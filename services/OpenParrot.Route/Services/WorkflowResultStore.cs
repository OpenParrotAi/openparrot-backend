using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Filesystem;

namespace OpenParrot.Route.Services;

/// <summary>
/// Publishes a deliberately small, user-curated view of terminal workflow output. The execution
/// artifact directory remains Route-internal and can continue to follow normal retention.
/// </summary>
public interface IWorkflowResultStore
{
    Task PublishAsync(string planId, CancellationToken cancellationToken);
    Task PublishTerminalPlansAsync(CancellationToken cancellationToken, string? ownerUserId = null);
    Task<IReadOnlyList<WorkflowResultDocument>> ListAsync(string userId, CancellationToken cancellationToken);
    Task<WorkspaceDirectoryListing?> ListDirectoryAsync(string userId, string? path, CancellationToken cancellationToken);
    Task<WorkspaceFolderListResponse?> ListFoldersAsync(string userId, string path, string? query, int? maxResults, CancellationToken cancellationToken);
    Task<WorkspaceSearchResponse> SearchAsync(string userId, string query, string? path, int? maxResults, CancellationToken cancellationToken);
    Task<WorkspaceFileDownload?> DownloadAsync(string userId, string path, CancellationToken cancellationToken);
    Task<WorkspaceFilePreview?> PreviewAsync(string userId, string path, CancellationToken cancellationToken);
    Task<WorkspaceFilePreview> SaveAsync(string userId, WorkspaceFileSaveRequest request, CancellationToken cancellationToken);
    Task<WorkspaceFilePreview> CreateFileAsync(string userId, WorkspaceFileCreateRequest request, CancellationToken cancellationToken);
    Task<WorkspaceEntry> CreateFolderAsync(string userId, WorkspaceFolderCreateRequest request, CancellationToken cancellationToken);
    Task<WorkspaceEntry> RenameAsync(string userId, WorkspaceEntryRenameRequest request, CancellationToken cancellationToken);
    Task<WorkspaceEntry> MoveAsync(string userId, WorkspaceEntryMoveRequest request, CancellationToken cancellationToken);
    Task DeleteEntryAsync(string userId, WorkspaceEntryDeleteRequest request, CancellationToken cancellationToken);
    Task<WorkflowResultRunInputSnapshot> StageRunInputAsync(string sourcePlanId, string userId, string targetPlanId, CancellationToken cancellationToken);
    Task<IReadOnlyList<WorkflowShareGrant>?> ListSharesAsync(string planId, string ownerUserId, CancellationToken cancellationToken);
    Task<bool> GrantAsync(string planId, string ownerUserId, string granteeUserId, CancellationToken cancellationToken);
    Task<bool> RevokeAsync(string planId, string ownerUserId, string granteeUserId, CancellationToken cancellationToken);
    Task<bool> DeleteAsync(string planId, string ownerUserId, CancellationToken cancellationToken);
    Task<bool> CanReadAsync(string planId, string userId, CancellationToken cancellationToken);
}

public sealed record WorkflowResultRunInputSnapshot(
    string SourcePlanId,
    string ResultRef,
    string WorkspacePath);

public sealed class WorkflowResultAccessException(string message, int statusCode, string? code = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string? Code { get; } = code;
}

public sealed class WorkflowResultStore(
    IServiceScopeFactory scopeFactory,
    IWorkflowArtifactStore artifacts,
    IWorkspacePathGuard workspaceGuard,
    ILogger<WorkflowResultStore> logger) : IWorkflowResultStore
{
    public const string WorkspaceId = "workflow-results";
    private const string RelativeRoot = "data/route/workflow-results";
    private const string RunInputRelativeRoot = "data/route/workflow-runs";
    private const int PreviewMaxBytes = 128 * 1024;
    private const int SearchMaxBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly HashSet<string> EditableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".css", ".csv", ".html", ".json", ".md", ".markdown", ".txt", ".ts", ".tsx", ".js", ".jsx", ".xml", ".yaml", ".yml"
    };
    private const string LegacyMissingReadme = "# Workflow result\n\nNo output files were available when this legacy run was published. The transient execution artifacts may already have expired.\n";
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> publicationLocks = new(StringComparer.Ordinal);

    public async Task PublishTerminalPlansAsync(CancellationToken cancellationToken, string? ownerUserId = null)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var ids = await db.DelegationPlans.AsNoTracking()
            .Where(plan => plan.Status == nameof(DelegationPlanStatus.Completed)
                || plan.Status == nameof(DelegationPlanStatus.Failed)
                || plan.Status == nameof(DelegationPlanStatus.Cancelled))
            .Where(plan => ownerUserId == null || plan.OwnerUserId == ownerUserId)
            .Where(plan => !db.WorkflowResultPublications.Any(publication =>
                publication.PlanId == plan.PlanId
                && (publication.PublishedAt != null || publication.DeletedAt != null)))
            .Select(plan => plan.PlanId)
            .ToArrayAsync(cancellationToken);
        foreach (var id in ids)
        {
            try
            {
                await PublishAsync(id, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One malformed or temporarily unavailable result must not prevent the rest of
                // the owner's completed workflows from appearing in the virtual workspace.
                logger.LogWarning(ex, "Publishing workflow result {PlanId} during reconciliation failed; it will be retried.", id);
            }
        }
    }

    public async Task PublishAsync(string planId, CancellationToken cancellationToken)
    {
        var publicationLock = publicationLocks.GetOrAdd(planId, static _ => new SemaphoreSlim(1, 1));
        await publicationLock.WaitAsync(cancellationToken);
        try
        {
            await PublishCoreAsync(planId, cancellationToken);
        }
        finally
        {
            publicationLock.Release();
        }
    }

    private async Task PublishCoreAsync(string planId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var plan = await db.DelegationPlans.FirstOrDefaultAsync(x => x.PlanId == planId, cancellationToken);
        if (plan is null || !IsTerminal(plan.Status)) return;

        var publication = await db.WorkflowResultPublications.FirstOrDefaultAsync(x => x.PlanId == planId, cancellationToken);
        if (publication?.DeletedAt is not null) return;

        using var workspace = workspaceGuard.OpenWorkspace();
        var destination = GetPlanWorkspaceRelative(plan.PlanId);
        var repairingPlaceholder = publication?.PublishedAt is not null;
        if (repairingPlaceholder)
        {
            RestoreInterruptedPlaceholderSwap(workspace, plan, destination);
            if (!IsExactLegacyPlaceholder(workspace, plan, destination)) return;
        }

        var resultNodes = SupportsNodeResultRecovery(plan.Status)
            ? await db.DelegationNodes.AsNoTracking()
                .Where(node => node.PlanId == plan.PlanId
                    && (node.Status == nameof(DelegationNodeStatus.Completed)
                        || node.Status == nameof(DelegationNodeStatus.Failed)))
                .OrderBy(node => node.Id)
                .ToArrayAsync(cancellationToken)
            : [];

        if (!repairingPlaceholder)
        {
            var workflowName = await ResolveWorkflowNameAsync(db, plan, cancellationToken);
            publication ??= new WorkflowResultPublicationEntity
            {
                PlanId = plan.PlanId,
                OwnerUserId = plan.OwnerUserId,
                TemplateId = plan.TemplateId,
                WorkflowName = workflowName,
                Status = plan.Status,
                CreatedAt = plan.CreatedAt,
                CompletedAt = plan.CompletedAt
            };
            if (publication.Id == 0) db.WorkflowResultPublications.Add(publication);
            else
            {
                publication.Status = plan.Status;
                publication.CompletedAt = plan.CompletedAt;
                publication.WorkflowName = workflowName;
            }
            await db.SaveChangesAsync(cancellationToken);
        }

        var staging = destination + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            workspace.CreateDirectory(staging);
            var snapshot = artifacts.GetPlanSnapshot(plan.PlanId);
            var publishedNodeOutput = false;
            foreach (var artifact in snapshot.Artifacts)
            {
                if (!TryOutputPath(plan.PlanId, artifact, out var source, out var targetRelative)) continue;
                try
                {
                    if (!workspace.TryGetEntry(source, out var sourceEntry) || sourceEntry!.Kind != RootedEntryKind.File) continue;
                }
                catch (RootedFileSystemException ex) when (ex.Failure == RootedFileSystemFailure.PolicyDenied)
                {
                    // An indexed link or mount boundary is excluded from publication. Actual
                    // reads still use rooted descriptors and abort on replacement races.
                    continue;
                }
                var target = JoinWorkspacePath(staging, targetRelative);
                await workspace.WriteFileAsync(target, overwrite: false, async (output, token) =>
                {
                    await using var input = workspace.OpenRead(source);
                    await input.CopyToAsync(output, token);
                }, cancellationToken);
                publishedNodeOutput = true;
            }

            var recoveredNodeOutput = resultNodes.Length > 0
                && await RecoverNodeOutputAsync(workspace, plan.PlanId, resultNodes, staging, cancellationToken);

            var nodeSummaries = BuildNodeSummaries(snapshot, resultNodes);
            var summary = BuildSummary(plan, nodeSummaries);
            await workspace.WriteAllTextAsync($"{staging}/summary.md", summary, overwrite: false, Encoding.UTF8, cancellationToken);
            var legacyMissing = !publishedNodeOutput
                && !recoveredNodeOutput
                && nodeSummaries.Count == 0
                && plan.CompletedAt is not null;
            if (repairingPlaceholder && legacyMissing)
            {
                workspace.Delete(staging, recursive: true);
                return;
            }
            if (legacyMissing)
            {
                await workspace.WriteAllTextAsync($"{staging}/README.md",
                    LegacyMissingReadme,
                    overwrite: false, Encoding.UTF8, cancellationToken);
            }

            if (repairingPlaceholder && !IsExactLegacyPlaceholder(workspace, plan, destination))
            {
                workspace.Delete(staging, recursive: true);
                return;
            }

            ReplaceDirectoryWithRollback(workspace, destination, staging, plan.PlanId);
            if (!repairingPlaceholder)
            {
                publication!.PublishedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is RootedFileSystemException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Publishing workflow result {PlanId} failed; it will be retried.", planId);
            if (workspace.TryGetEntry(staging, out _)) workspace.Delete(staging, recursive: true);
        }
    }

    public async Task<IReadOnlyList<WorkflowResultDocument>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var owned = await db.WorkflowResultPublications.AsNoTracking()
            .Where(x => x.OwnerUserId == userId && x.DeletedAt == null && x.PublishedAt != null)
            .OrderByDescending(x => x.CompletedAt).ToListAsync(cancellationToken);
        var shared = await (from publication in db.WorkflowResultPublications.AsNoTracking()
                            join grant in db.WorkflowResultShares.AsNoTracking() on publication.PlanId equals grant.PlanId
                            where grant.GranteeUserId == userId && publication.DeletedAt == null && publication.PublishedAt != null
                            select publication).OrderByDescending(x => x.CompletedAt).ToListAsync(cancellationToken);
        return owned.Select(Map).Concat(shared.Select(x => Map(x) with { IsSharedWithCurrentUser = true })).ToArray();
    }

    public async Task<WorkspaceDirectoryListing?> ListDirectoryAsync(string userId, string? path, CancellationToken cancellationToken)
    {
        // Completion-time publication is best-effort so that it can never strand a workflow.
        // Reconcile the current owner's missing publications at the read boundary as well; this
        // makes the workspace self-healing immediately instead of waiting for the periodic sweep.
        await PublishTerminalPlansAsync(cancellationToken, userId);
        if (HasTraversalSegment(path)) return null;
        var normalized = NormalizePath(path);
        var documents = await ListAsync(userId, cancellationToken);
        if (normalized.Length == 0)
        {
            return new WorkspaceDirectoryListing(WorkspaceId, "", [
                DirectoryEntry("mine", "Mine"),
                DirectoryEntry("shared", "Shared with me")]);
        }
        var segments = normalized.Split('/');
        if (segments.Length == 1 && (segments[0] == "mine" || segments[0] == "shared"))
        {
            var wantShared = segments[0] == "shared";
            return new WorkspaceDirectoryListing(WorkspaceId, normalized, documents
                .Where(x => x.IsSharedWithCurrentUser == wantShared)
                .Select(x => new WorkspaceEntry(WorkspaceId, $"{segments[0]}/{x.PlanId}", x.WorkflowName, WorkspaceEntryKind.Directory, null, x.CompletedAt, null, false, x.PlanId, x.OwnerUserId, x.Status, !wantShared, !wantShared))
                .ToArray());
        }
        if (segments.Length < 2 || segments[0] is not ("mine" or "shared")) return null;
        var plan = documents.FirstOrDefault(x => x.PlanId == segments[1] && x.IsSharedWithCurrentUser == (segments[0] == "shared"));
        if (plan is null) return null;
        await TryRepairPublishedPlaceholderAsync(plan.PlanId, cancellationToken);
        var relative = string.Join('/', segments.Skip(2));
        using var workspace = workspaceGuard.OpenWorkspace();
        var directoryRelative = JoinWorkspacePath(GetPlanWorkspaceRelative(plan.PlanId), relative);
        if (!workspace.TryGetEntry(directoryRelative, out var directory)
            || directory!.Kind != OpenParrot.Shared.Filesystem.RootedEntryKind.Directory) return null;
        var entries = workspace.Enumerate(directoryRelative).OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry => ToEntry(plan, normalized, entry)).ToArray();
        return new WorkspaceDirectoryListing(WorkspaceId, normalized, entries);
    }

    public async Task<WorkspaceFileDownload?> DownloadAsync(string userId, string path, CancellationToken cancellationToken)
    {
        await PublishTerminalPlansAsync(cancellationToken, userId);
        var (plan, relative) = await ResolveDocumentPathAsync(userId, path, cancellationToken);
        if (plan is null || string.IsNullOrWhiteSpace(relative)) return null;
        await TryRepairPublishedPlaceholderAsync(plan.PlanId, cancellationToken);
        try
        {
            using var workspace = workspaceGuard.OpenWorkspace();
            var full = JoinWorkspacePath(GetPlanWorkspaceRelative(plan.PlanId), relative);
            if (!workspace.TryGetEntry(full, out var entry) || entry!.Kind != RootedEntryKind.File) return null;
            await using var input = workspace.OpenRead(full, out var info);
            if (info.Length > WorkspaceDownloads.MaxBytes) throw new WorkspaceDownloadLimitException();
            return new(WorkspaceDownloads.SafeName(info.Name), await WorkspaceDownloads.ReadAsync(input, cancellationToken));
        }
        catch (WorkspaceDownloadLimitException ex) { throw AccessError(ex.Message, StatusCodes.Status413PayloadTooLarge); }
        catch (RootedFileSystemException) { throw AccessError("Workflow result file is unavailable.", StatusCodes.Status404NotFound); }
    }

    public async Task<WorkspaceFilePreview?> PreviewAsync(string userId, string path, CancellationToken cancellationToken)
    {
        await PublishTerminalPlansAsync(cancellationToken, userId);
        var (plan, relative) = await ResolveDocumentPathAsync(userId, path, cancellationToken);
        if (plan is null || string.IsNullOrWhiteSpace(relative)) return null;
        await TryRepairPublishedPlaceholderAsync(plan.PlanId, cancellationToken);
        using var workspace = workspaceGuard.OpenWorkspace();
        var fileRelative = JoinWorkspacePath(GetPlanWorkspaceRelative(plan.PlanId), relative);
        if (!workspace.TryGetEntry(fileRelative, out var entry)
            || entry!.Kind != OpenParrot.Shared.Filesystem.RootedEntryKind.File) return null;
        return await ReadPreviewAsync(workspace, fileRelative, path, cancellationToken);
    }

    private static async Task<WorkspaceFilePreview> ReadPreviewAsync(OpenParrot.Shared.Filesystem.IRootedFileSystemSession workspace, string relativePath, string path, CancellationToken cancellationToken)
    {
        await using var stream = workspace.OpenRead(relativePath, out var info);
        if (!IsEditableText(relativePath))
            return new WorkspaceFilePreview(WorkspaceId, NormalizePath(path), info.Name, MediaType(relativePath),
                info.Length ?? 0, info.LastWriteTimeUtc, false, null, null);
        using var output = new MemoryStream();
        await stream.CopyToAsync(output, cancellationToken);
        var bytes = output.ToArray();
        var text = IsEditableText(relativePath) ? Encoding.UTF8.GetString(bytes.AsSpan(0, Math.Min(bytes.Length, PreviewMaxBytes))) : null;
        return new WorkspaceFilePreview(WorkspaceId, NormalizePath(path), info.Name, MediaType(relativePath), info.Length ?? 0,
            info.LastWriteTimeUtc, bytes.Length > PreviewMaxBytes, text, ComputeVersion(bytes));
    }

    public async Task<WorkspaceFolderListResponse?> ListFoldersAsync(
        string userId,
        string path,
        string? query,
        int? maxResults,
        CancellationToken cancellationToken)
    {
        var access = await ResolveMutablePathAsync(userId, path, requireChild: false, cancellationToken);
        if (access is null) return null;
        var rootPath = $"{access.Value.Namespace}/{access.Value.Plan.PlanId}";
        using var workspace = workspaceGuard.OpenWorkspace();
        var root = GetPlanWorkspaceRelative(access.Value.Plan.PlanId);
        if (!workspace.TryGetEntry(root, out var rootEntry)) return null;
        var trimmed = query?.Trim();
        var limit = Math.Clamp(maxResults ?? 500, 1, 1000);
        var folders = new List<WorkspaceEntry>
        {
            new(WorkspaceId, rootPath, access.Value.Plan.WorkflowName, WorkspaceEntryKind.Directory, null,
                rootEntry!.LastWriteTimeUtc, null, false, access.Value.Plan.PlanId, access.Value.Plan.OwnerUserId, access.Value.Plan.Status)
        };
        foreach (var folder in workspace.Enumerate(root, recursive: true).Where(entry => entry.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory).OrderBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (folders.Count >= limit) break;
            var relative = folder.RelativePath[(root.Length + 1)..];
            var entryPath = $"{rootPath}/{relative}";
            var name = folder.Name;
            if (!string.IsNullOrWhiteSpace(trimmed)
                && !name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                && !entryPath.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) continue;
            folders.Add(new WorkspaceEntry(WorkspaceId, entryPath, name, WorkspaceEntryKind.Directory, null,
                folder.LastWriteTimeUtc, null, false, access.Value.Plan.PlanId, access.Value.Plan.OwnerUserId, access.Value.Plan.Status));
        }
        return new WorkspaceFolderListResponse(WorkspaceId, string.IsNullOrWhiteSpace(trimmed) ? null : trimmed, folders);
    }

    public async Task<WorkspaceSearchResponse> SearchAsync(string userId, string query, string? path, int? maxResults, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query)) throw AccessError("query is required.", StatusCodes.Status400BadRequest);
        if (HasTraversalSegment(path)) throw AccessError("Workflow result search path traversal is not allowed.", StatusCodes.Status400BadRequest);
        var needle = query.Trim();
        var scopedPath = NormalizePath(path);
        var limit = Math.Clamp(maxResults ?? 20, 1, 50);
        var documents = await ListAsync(userId, cancellationToken);
        var results = new List<WorkspaceSearchResult>();
        foreach (var plan in documents)
        {
            using var workspace = workspaceGuard.OpenWorkspace();
            var root = GetPlanWorkspaceRelative(plan.PlanId);
            if (!workspace.TryGetEntry(root, out _)) continue;
            var prefix = plan.IsSharedWithCurrentUser ? "shared" : "mine";
            var publicRoot = $"{prefix}/{plan.PlanId}";
            if (!string.IsNullOrEmpty(scopedPath)
                && !string.Equals(scopedPath, prefix, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(scopedPath, publicRoot, StringComparison.OrdinalIgnoreCase)
                && !scopedPath.StartsWith($"{publicRoot}/", StringComparison.OrdinalIgnoreCase)) continue;
            var scopedRoot = scopedPath.StartsWith($"{publicRoot}/", StringComparison.OrdinalIgnoreCase)
                ? JoinWorkspacePath(root, scopedPath[(publicRoot.Length + 1)..])
                : root;
            if (!workspace.TryGetEntry(scopedRoot, out var scopeEntry) || scopeEntry!.Kind != OpenParrot.Shared.Filesystem.RootedEntryKind.Directory) continue;
            foreach (var file in workspace.Enumerate(scopedRoot, recursive: true).Where(entry => entry.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.File).OrderBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (results.Count >= limit) break;
                if (file.Length > SearchMaxBytes) continue;
                var relative = file.RelativePath[(root.Length + 1)..];
                var resultPath = $"{prefix}/{plan.PlanId}/{relative}";
                int? lineNumber = null;
                string? snippet = null;
                if (file.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)) snippet = resultPath;

                if (snippet is null && IsEditableText(file.Name))
                {
                    var lines = (await workspace.ReadAllTextAsync(file.RelativePath, cancellationToken)).Split('\n');
                    for (var index = 0; index < lines.Length; index++)
                    {
                        if (!lines[index].Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
                        lineNumber = index + 1;
                        snippet = lines[index].Trim();
                        if (snippet.Length > 240) snippet = snippet[..240];
                        break;
                    }
                }
                if (snippet is not null) results.Add(new WorkspaceSearchResult(WorkspaceId, resultPath, file.Name, lineNumber, snippet,
                    file.LastWriteTimeUtc, file.Length ?? 0));
            }
            if (results.Count >= limit) break;
        }
        return new WorkspaceSearchResponse(WorkspaceId, needle, results);
    }

    public async Task<WorkspaceFilePreview> SaveAsync(string userId, WorkspaceFileSaveRequest request, CancellationToken cancellationToken)
    {
        var access = await RequireMutablePathAsync(userId, request.Path, requireChild: true, cancellationToken);
        var gate = publicationLocks.GetOrAdd(access.Plan.PlanId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureCanAccessAsync(access.Plan.PlanId, userId, cancellationToken);
            using var workspace = workspaceGuard.OpenWorkspace();
            var full = JoinWorkspacePath(GetPlanWorkspaceRelative(access.Plan.PlanId), access.Relative);
            if (!workspace.TryGetEntry(full, out var current) || current!.Kind != OpenParrot.Shared.Filesystem.RootedEntryKind.File) throw AccessError("Workflow result file was not found.", StatusCodes.Status404NotFound);
            if (!IsEditableText(full)) throw AccessError("Workflow result file type cannot be edited.", StatusCodes.Status400BadRequest);
            var currentBytes = await workspace.ReadAllBytesAsync(full, cancellationToken);
            if (currentBytes.Length > PreviewMaxBytes)
                throw AccessError("Truncated workflow result previews are read-only.", StatusCodes.Status400BadRequest);
            if (string.IsNullOrWhiteSpace(request.ExpectedVersion)
                || !CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(ComputeVersion(currentBytes)),
                    Encoding.ASCII.GetBytes(request.ExpectedVersion)))
                throw AccessError("The workflow result changed after it was opened. Reload it before saving.", StatusCodes.Status409Conflict, "workflow_result_edit_conflict");
            ValidateEditableText(full, request.Text ?? string.Empty);
            await workspace.WriteAllTextAsync(full, request.Text ?? string.Empty, overwrite: true, Utf8NoBom, cancellationToken);
            return await ReadPreviewAsync(workspace, full, request.Path, cancellationToken);
        }
        finally { gate.Release(); }
    }

    public async Task<WorkspaceFilePreview> CreateFileAsync(string userId, WorkspaceFileCreateRequest request, CancellationToken cancellationToken)
    {
        var access = await RequireMutablePathAsync(userId, request.FolderPath, requireChild: false, cancellationToken);
        var gate = publicationLocks.GetOrAdd(access.Plan.PlanId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureCanAccessAsync(access.Plan.PlanId, userId, cancellationToken);
            using var workspace = workspaceGuard.OpenWorkspace();
            var root = GetPlanWorkspaceRelative(access.Plan.PlanId);
            var folder = JoinWorkspacePath(root, access.Relative);
            if (!workspace.TryGetEntry(folder, out var folderEntry, allowRoot: true) || folderEntry!.Kind != OpenParrot.Shared.Filesystem.RootedEntryKind.Directory) throw AccessError("Workflow result folder was not found.", StatusCodes.Status404NotFound);
            var (name, text) = NormalizeCreatedFile(request);
            var target = JoinWorkspacePath(folder, name);
            if (workspace.TryGetEntry(target, out _)) throw AccessError("An entry with this name already exists.", StatusCodes.Status409Conflict);
            ValidateEditableText(target, text);
            await workspace.WriteAllTextAsync(target, text, overwrite: false, Utf8NoBom, cancellationToken);
            return await ReadPreviewAsync(workspace, target, JoinWorkspacePath(request.FolderPath, name), cancellationToken);
        }
        finally { gate.Release(); }
    }

    public async Task<WorkspaceEntry> CreateFolderAsync(string userId, WorkspaceFolderCreateRequest request, CancellationToken cancellationToken)
    {
        var access = await RequireMutablePathAsync(userId, request.FolderPath, requireChild: false, cancellationToken);
        var gate = publicationLocks.GetOrAdd(access.Plan.PlanId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureCanAccessAsync(access.Plan.PlanId, userId, cancellationToken);
            using var workspace = workspaceGuard.OpenWorkspace();
            var root = GetPlanWorkspaceRelative(access.Plan.PlanId);
            var folder = JoinWorkspacePath(root, access.Relative);
            if (!workspace.TryGetEntry(folder, out var folderEntry, allowRoot: true) || folderEntry!.Kind != OpenParrot.Shared.Filesystem.RootedEntryKind.Directory) throw AccessError("Workflow result folder was not found.", StatusCodes.Status404NotFound);
            var name = NormalizeEntryName(request.Name, null);
            var target = JoinWorkspacePath(folder, name);
            if (workspace.TryGetEntry(target, out _)) throw AccessError("An entry with this name already exists.", StatusCodes.Status409Conflict);
            workspace.CreateDirectory(target);
            return ToEntry(access.Plan, request.FolderPath, workspace.GetEntry(target));
        }
        finally { gate.Release(); }
    }

    public async Task<WorkspaceEntry> RenameAsync(string userId, WorkspaceEntryRenameRequest request, CancellationToken cancellationToken)
    {
        var access = await RequireMutablePathAsync(userId, request.Path, requireChild: true, cancellationToken);
        EnsureSummaryCanMove(access.Relative);
        var gate = publicationLocks.GetOrAdd(access.Plan.PlanId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureCanAccessAsync(access.Plan.PlanId, userId, cancellationToken);
            using var workspace = workspaceGuard.OpenWorkspace();
            var root = GetPlanWorkspaceRelative(access.Plan.PlanId);
            var source = JoinWorkspacePath(root, access.Relative);
            if (!workspace.TryGetEntry(source, out var sourceEntry))
                throw AccessError("Workflow result entry was not found.", StatusCodes.Status404NotFound);
            var isDirectory = sourceEntry!.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory;
            var name = NormalizeEntryName(request.Name, isDirectory ? null : Path.GetExtension(sourceEntry.Name));
            var parentRelative = ParentPath(access.Relative);
            var target = JoinWorkspacePath(root, JoinWorkspacePath(parentRelative, name));
            if (workspace.TryGetEntry(target, out _)) throw AccessError("An entry with this name already exists.", StatusCodes.Status409Conflict);
            workspace.Move(source, target);
            return ToEntry(access.Plan, $"{access.Namespace}/{access.Plan.PlanId}/{parentRelative}".TrimEnd('/'), workspace.GetEntry(target));
        }
        finally { gate.Release(); }
    }

    public async Task<WorkspaceEntry> MoveAsync(string userId, WorkspaceEntryMoveRequest request, CancellationToken cancellationToken)
    {
        var sourceAccess = await RequireMutablePathAsync(userId, request.Path, requireChild: true, cancellationToken);
        EnsureSummaryCanMove(sourceAccess.Relative);
        var destinationAccess = await RequireMutablePathAsync(userId, request.DestinationFolderPath, requireChild: false, cancellationToken);
        if (!string.Equals(sourceAccess.Plan.PlanId, destinationAccess.Plan.PlanId, StringComparison.Ordinal)
            || !string.Equals(sourceAccess.Namespace, destinationAccess.Namespace, StringComparison.Ordinal))
            throw AccessError("Workflow result entries cannot be moved between results.", StatusCodes.Status400BadRequest);
        var gate = publicationLocks.GetOrAdd(sourceAccess.Plan.PlanId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureCanAccessAsync(sourceAccess.Plan.PlanId, userId, cancellationToken);
            using var workspace = workspaceGuard.OpenWorkspace();
            var root = GetPlanWorkspaceRelative(sourceAccess.Plan.PlanId);
            var source = JoinWorkspacePath(root, sourceAccess.Relative);
            var destination = JoinWorkspacePath(root, destinationAccess.Relative);
            if (!workspace.TryGetEntry(source, out var sourceEntry))
                throw AccessError("Workflow result entry was not found.", StatusCodes.Status404NotFound);
            if (!workspace.TryGetEntry(destination, out var destinationEntry) || destinationEntry!.Kind != OpenParrot.Shared.Filesystem.RootedEntryKind.Directory) throw AccessError("Destination folder was not found.", StatusCodes.Status404NotFound);
            if (sourceEntry!.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory && IsSameOrInside(destination, source)) throw AccessError("A folder cannot be moved into itself.", StatusCodes.Status400BadRequest);
            var target = JoinWorkspacePath(destination, sourceEntry.Name);
            if (workspace.TryGetEntry(target, out _)) throw AccessError("An entry with this name already exists in the destination folder.", StatusCodes.Status409Conflict);
            workspace.Move(source, target);
            return ToEntry(sourceAccess.Plan, request.DestinationFolderPath, workspace.GetEntry(target));
        }
        finally { gate.Release(); }
    }

    public async Task DeleteEntryAsync(string userId, WorkspaceEntryDeleteRequest request, CancellationToken cancellationToken)
    {
        var access = await RequireMutablePathAsync(userId, request.Path, requireChild: true, cancellationToken);
        EnsureSummaryCanMove(access.Relative);
        var gate = publicationLocks.GetOrAdd(access.Plan.PlanId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureCanAccessAsync(access.Plan.PlanId, userId, cancellationToken);
            using var workspace = workspaceGuard.OpenWorkspace();
            var target = JoinWorkspacePath(GetPlanWorkspaceRelative(access.Plan.PlanId), access.Relative);
            if (!workspace.TryGetEntry(target, out var entry)) throw AccessError("Workflow result entry was not found.", StatusCodes.Status404NotFound);
            if (entry!.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory
                && !request.Recursive && workspace.Enumerate(target).Count > 0) throw AccessError("Folder is not empty.", StatusCodes.Status400BadRequest);
            workspace.Delete(target, request.Recursive);
        }
        finally { gate.Release(); }
    }

    public async Task<WorkflowResultRunInputSnapshot> StageRunInputAsync(string sourcePlanId, string userId, string targetPlanId, CancellationToken cancellationToken)
    {
        var gate = publicationLocks.GetOrAdd(sourcePlanId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureCanAccessAsync(sourcePlanId, userId, cancellationToken);
            using var workspace = workspaceGuard.OpenWorkspace();
            var source = GetPlanWorkspaceRelative(sourcePlanId);
            if (!workspace.TryGetEntry(source, out var sourceEntry) || sourceEntry!.Kind != RootedEntryKind.Directory)
                throw AccessError("Workflow result was not found.", StatusCodes.Status404NotFound);
            var relative = $"{RunInputRelativeRoot}/{WorkflowArtifactStore.SanitizePathSegment(targetPlanId)}/inputs/workflow-result";
            var destination = relative;
            var staging = destination + ".staging-" + Guid.NewGuid().ToString("N");
            try
            {
                CopyDirectory(workspace, source, staging, cancellationToken);
                if (workspace.TryGetEntry(destination, out _)) workspace.Delete(destination, recursive: true);
                workspace.Move(staging, destination);
                await workspace.WriteAllTextAsync(
                    $"{ParentPath(destination)}/workflow-result.json",
                    JsonSerializer.Serialize(new WorkflowResultRunInputSnapshot(
                        sourcePlanId,
                        $"workflow://{Uri.EscapeDataString(sourcePlanId)}/summary.md",
                        relative), new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }),
                    overwrite: true, Utf8NoBom,
                    cancellationToken);
            }
            finally { if (workspace.TryGetEntry(staging, out _)) workspace.Delete(staging, recursive: true); }
            return new WorkflowResultRunInputSnapshot(sourcePlanId, $"workflow://{Uri.EscapeDataString(sourcePlanId)}/summary.md", relative);
        }
        finally { gate.Release(); }
    }

    private async Task<(WorkflowResultDocument Plan, string Namespace, string Relative)?> ResolveMutablePathAsync(
        string userId,
        string path,
        bool requireChild,
        CancellationToken cancellationToken)
    {
        if (HasTraversalSegment(path))
            throw AccessError("Workflow result paths cannot contain traversal segments.", StatusCodes.Status400BadRequest);
        var normalized = NormalizePath(path);
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || segments[0] is not ("mine" or "shared")) return null;
        if (requireChild && segments.Length < 3) return null;
        var documents = await ListAsync(userId, cancellationToken);
        var plan = documents.FirstOrDefault(x => x.PlanId == segments[1] && x.IsSharedWithCurrentUser == (segments[0] == "shared"));
        return plan is null ? null : (plan, segments[0], string.Join('/', segments.Skip(2)));
    }

    private async Task<(WorkflowResultDocument Plan, string Namespace, string Relative)> RequireMutablePathAsync(
        string userId,
        string path,
        bool requireChild,
        CancellationToken cancellationToken)
        => await ResolveMutablePathAsync(userId, path, requireChild, cancellationToken)
            ?? throw AccessError("Workflow result path was not found or cannot be changed.", StatusCodes.Status404NotFound);

    private async Task EnsureCanAccessAsync(string planId, string userId, CancellationToken cancellationToken)
    {
        if (!await CanReadAsync(planId, userId, cancellationToken))
            throw AccessError("Workflow result was not found.", StatusCodes.Status404NotFound);
    }

    private static WorkflowResultAccessException AccessError(string message, int statusCode, string? code = null)
        => new(message, statusCode, code);

    private static string ComputeVersion(ReadOnlySpan<byte> bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void ValidateEditableText(string path, string text)
    {
        var extension = Path.GetExtension(path);
        if (string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase))
        {
            try { using var _ = JsonDocument.Parse(text); }
            catch (JsonException ex) { throw AccessError($"Workflow result JSON is invalid: {ex.Message}", StatusCodes.Status400BadRequest); }
        }
    }

    private static (string Name, string Text) NormalizeCreatedFile(WorkspaceFileCreateRequest request)
    {
        var kind = request.Kind?.Trim().ToLowerInvariant();
        var extension = kind switch
        {
            "json" => ".json",
            "text" or "txt" => ".txt",
            null or "" or "markdown" => ".md",
            _ => throw AccessError("Workspace file kind is invalid.", StatusCodes.Status400BadRequest)
        };
        var name = NormalizeEntryName(request.Name, extension);
        var text = request.Text ?? (extension switch
        {
            ".json" => "{}",
            ".txt" => string.Empty,
            _ => $"# {Path.GetFileNameWithoutExtension(name)}{Environment.NewLine}"
        });
        return (name, text);
    }

    private static string NormalizeEntryName(string raw, string? requiredExtension)
    {
        var name = raw.Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw AccessError("Workflow result entry name is invalid.", StatusCodes.Status400BadRequest);
        if (!string.IsNullOrWhiteSpace(requiredExtension) && !name.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase)) name += requiredExtension;
        return name;
    }

    private static void EnsureSummaryCanMove(string relative)
    {
        if (string.Equals(NormalizePath(relative), "summary.md", StringComparison.OrdinalIgnoreCase))
            throw AccessError("summary.md is the stable workflow result entry point and cannot be moved, renamed, or deleted.", StatusCodes.Status400BadRequest);
    }

    private static string ParentPath(string value)
    {
        var normalized = NormalizePath(value);
        var index = normalized.LastIndexOf('/');
        return index < 0 ? string.Empty : normalized[..index];
    }

    private static string JoinWorkspacePath(string left, string right)
        => string.Join('/', new[] { NormalizePath(left), NormalizePath(right) }.Where(x => x.Length > 0));

    private static bool IsSameOrInside(string path, string root)
    {
        var candidate = NormalizePath(path);
        var boundary = NormalizePath(root);
        return string.Equals(candidate, boundary, PathComparison)
            || candidate.StartsWith(boundary + '/', PathComparison);
    }

    private static void CopyDirectory(
        IRootedFileSystemSession workspace,
        string source,
        string destination,
        CancellationToken cancellationToken)
    {
        workspace.CreateDirectory(destination);
        foreach (var entry in workspace.Enumerate(source, recursive: true))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = entry.RelativePath[(source.Length + 1)..];
            var target = JoinWorkspacePath(destination, relative);
            if (entry.Kind == RootedEntryKind.Directory)
            {
                workspace.CreateDirectory(target);
                continue;
            }

            workspace.WriteFile(target, overwrite: false, output =>
            {
                using var input = workspace.OpenRead(entry.RelativePath);
                input.CopyTo(output);
            });
        }
    }

    public async Task<IReadOnlyList<WorkflowShareGrant>?> ListSharesAsync(string planId, string ownerUserId, CancellationToken cancellationToken)
    {
        if (!await IsOwnerAsync(planId, ownerUserId, cancellationToken)) return null;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        return await db.WorkflowResultShares.AsNoTracking().Where(x => x.PlanId == planId)
            .OrderBy(x => x.CreatedAt).Select(x => new WorkflowShareGrant(x.GranteeUserId, x.CreatedAt)).ToArrayAsync(cancellationToken);
    }

    public async Task<bool> GrantAsync(string planId, string ownerUserId, string granteeUserId, CancellationToken cancellationToken)
    {
        var gate = publicationLocks.GetOrAdd(planId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (string.Equals(ownerUserId, granteeUserId, StringComparison.Ordinal) || !await IsOwnerAsync(planId, ownerUserId, cancellationToken)) return false;
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            if (!await db.WorkflowResultShares.AnyAsync(x => x.PlanId == planId && x.GranteeUserId == granteeUserId, cancellationToken))
            {
                db.WorkflowResultShares.Add(new WorkflowResultShareEntity { PlanId = planId, GranteeUserId = granteeUserId, CreatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(cancellationToken);
            }
            return true;
        }
        finally { gate.Release(); }
    }

    public async Task<bool> RevokeAsync(string planId, string ownerUserId, string granteeUserId, CancellationToken cancellationToken)
    {
        var gate = publicationLocks.GetOrAdd(planId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!await IsOwnerAsync(planId, ownerUserId, cancellationToken)) return false;
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            var grant = await db.WorkflowResultShares.FirstOrDefaultAsync(x => x.PlanId == planId && x.GranteeUserId == granteeUserId, cancellationToken);
            if (grant is null) return false;
            db.WorkflowResultShares.Remove(grant); await db.SaveChangesAsync(cancellationToken); return true;
        }
        finally { gate.Release(); }
    }

    public async Task<bool> DeleteAsync(string planId, string ownerUserId, CancellationToken cancellationToken)
    {
        var publicationLock = publicationLocks.GetOrAdd(planId, static _ => new SemaphoreSlim(1, 1));
        await publicationLock.WaitAsync(cancellationToken);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            var publication = await db.WorkflowResultPublications.FirstOrDefaultAsync(
                x => x.PlanId == planId && x.OwnerUserId == ownerUserId && x.DeletedAt == null,
                cancellationToken);
            if (publication is null) return false;

            publication.DeletedAt = DateTimeOffset.UtcNow;
            db.WorkflowResultShares.RemoveRange(db.WorkflowResultShares.Where(x => x.PlanId == planId));
            await db.SaveChangesAsync(cancellationToken);
            using var workspace = workspaceGuard.OpenWorkspace();
            var root = GetPlanWorkspaceRelative(planId);
            if (workspace.TryGetEntry(root, out _)) workspace.Delete(root, recursive: true);
            return true;
        }
        finally
        {
            publicationLock.Release();
        }
    }

    public async Task<bool> CanReadAsync(string planId, string userId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        return await db.WorkflowResultPublications.AnyAsync(x => x.PlanId == planId && x.DeletedAt == null &&
            (x.OwnerUserId == userId || db.WorkflowResultShares.Any(grant => grant.PlanId == x.PlanId && grant.GranteeUserId == userId)), cancellationToken);
    }

    private async Task<bool> IsOwnerAsync(string planId, string ownerUserId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        return await db.WorkflowResultPublications.AnyAsync(x => x.PlanId == planId && x.OwnerUserId == ownerUserId && x.DeletedAt == null, ct);
    }

    private async Task<(WorkflowResultDocument? Plan, string Relative)> ResolveDocumentPathAsync(string userId, string path, CancellationToken ct)
    {
        if (HasTraversalSegment(path)) return (null, "");
        var normalized = NormalizePath(path); var segments = normalized.Split('/');
        if (segments.Length < 3 || segments[0] is not ("mine" or "shared")) return (null, "");
        var documents = await ListAsync(userId, ct);
        var plan = documents.FirstOrDefault(x => x.PlanId == segments[1] && x.IsSharedWithCurrentUser == (segments[0] == "shared"));
        return (plan, string.Join('/', segments.Skip(2)));
    }

    private static bool IsTerminal(string status) => status is nameof(DelegationPlanStatus.Completed) or nameof(DelegationPlanStatus.Failed) or nameof(DelegationPlanStatus.Cancelled);
    private static bool SupportsNodeResultRecovery(string status) => status is nameof(DelegationPlanStatus.Completed) or nameof(DelegationPlanStatus.Failed);
    private static WorkflowResultDocument Map(WorkflowResultPublicationEntity x) => new(x.PlanId, x.OwnerUserId, x.TemplateId, x.WorkflowName, x.Status, x.CreatedAt, x.CompletedAt, x.PublishedAt!.Value, $"workflow://{Uri.EscapeDataString(x.PlanId)}/summary.md");
    private static WorkspaceEntry DirectoryEntry(string path, string name) => new(WorkspaceId, path, name, WorkspaceEntryKind.Directory, null, null, null, false);
    private static string NormalizePath(string? path) => string.Join('/', (path ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(x => x != "." && x != ".."));
    private static bool HasTraversalSegment(string? path)
        => (path ?? string.Empty).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment is "." or "..");
    private static string GetPlanWorkspaceRelative(string planId)
        => $"{RelativeRoot}/{WorkflowArtifactStore.SanitizePathSegment(planId)}";
    private static bool TryOutputPath(string planId, WorkflowArtifactDocument artifact, out string source, out string target)
    {
        source = NormalizePath(artifact.WorkspacePath);
        var prefix = $"data/route/workflow-runs/{WorkflowArtifactStore.SanitizePathSegment(planId)}/nodes/";
        if (!source.StartsWith(prefix, PathComparison) || HasTraversalSegment(artifact.WorkspacePath)) { target = ""; return false; }
        var parts = artifact.WorkspacePath.Replace('\\', '/').Split('/');
        if (parts.Length < 8 || parts[4] != "nodes" || parts[6] != "outputs") { target = ""; return false; }
        target = $"nodes/{parts[5]}/{string.Join('/', parts.Skip(7))}"; return true;
    }

    private async Task<bool> RecoverNodeOutputAsync(
        IRootedFileSystemSession workspace,
        string planId,
        IReadOnlyList<DelegationNodeEntity> nodes,
        string staging,
        CancellationToken cancellationToken)
    {
        var recoveredAny = false;
        foreach (var node in nodes)
        {
            var paths = artifacts.GetNodePaths(planId, node.NodeId);
            var sourceOutput = paths.OutputDirectoryWorkspacePath;
            var targetOutput = JoinWorkspacePath(staging, $"nodes/{WorkflowArtifactStore.SanitizePathSegment(node.NodeId)}");

            if (workspace.TryGetEntry(sourceOutput, out var outputEntry) && outputEntry!.Kind == RootedEntryKind.Directory)
            {
                foreach (var source in workspace.Enumerate(sourceOutput, recursive: true).Where(entry => entry.Kind == RootedEntryKind.File))
                {
                    var relative = source.RelativePath[(sourceOutput.Length + 1)..];
                    var target = JoinWorkspacePath(targetOutput, relative);
                    if (workspace.TryGetEntry(target, out _))
                    {
                        recoveredAny = true;
                        continue;
                    }

                    await workspace.WriteFileAsync(target, overwrite: false, async (output, token) =>
                    {
                        await using var input = workspace.OpenRead(source.RelativePath);
                        await input.CopyToAsync(output, token);
                    }, cancellationToken);
                    recoveredAny = true;
                }
            }

            if (string.IsNullOrWhiteSpace(node.FinalText)) continue;
            var finalResponse = JoinWorkspacePath(targetOutput, "final-response.md");
            if (workspace.TryGetEntry(finalResponse, out _))
            {
                recoveredAny = true;
                continue;
            }

            workspace.CreateDirectory(targetOutput);
            await workspace.WriteAllTextAsync(finalResponse, node.FinalText, overwrite: false, Encoding.UTF8, cancellationToken);
            recoveredAny = true;
        }

        return recoveredAny;
    }

    private async Task TryRepairPublishedPlaceholderAsync(string planId, CancellationToken cancellationToken)
    {
        try
        {
            await PublishAsync(planId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Repair is opportunistic. A failed repair must not make an existing durable
            // result unavailable to its owner or a user with whom it was shared.
            logger.LogWarning(ex, "Repairing published workflow result placeholder {PlanId} failed.", planId);
        }
    }

    private static bool IsExactLegacyPlaceholder(
        IRootedFileSystemSession workspace,
        DelegationPlanEntity plan,
        string destination)
    {
        if (!SupportsNodeResultRecovery(plan.Status)
            || !workspace.TryGetEntry(destination, out var destinationEntry)
            || destinationEntry!.Kind != RootedEntryKind.Directory) return false;
        try
        {
            var entries = workspace.Enumerate(destination).ToArray();
            if (entries.Length != 2) return false;

            var readme = entries.FirstOrDefault(entry => string.Equals(entry.Name, "README.md", StringComparison.Ordinal));
            var summary = entries.FirstOrDefault(entry => string.Equals(entry.Name, "summary.md", StringComparison.Ordinal));
            if (readme is null || summary is null || readme.Kind != RootedEntryKind.File || summary.Kind != RootedEntryKind.File) return false;

            var summaryText = ReadGeneratedText(workspace, summary.RelativePath);
            return ReadGeneratedText(workspace, readme.RelativePath) == NormalizeGeneratedText(LegacyMissingReadme)
                && (summaryText == NormalizeGeneratedText(BuildSummaryHeader(plan.Status))
                    || summaryText == $"# Workflow result\n\nStatus: {plan.Status}");
        }
        catch (Exception ex) when (ex is RootedFileSystemException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void RestoreInterruptedPlaceholderSwap(
        IRootedFileSystemSession workspace,
        DelegationPlanEntity plan,
        string destination)
    {
        if (workspace.TryGetEntry(destination, out _)) return;

        var parent = ParentPath(destination);
        if (!workspace.TryGetEntry(parent, out var parentEntry) || parentEntry!.Kind != RootedEntryKind.Directory) return;
        var backupPrefix = destination[(destination.LastIndexOf('/') + 1)..] + ".backup-";
        try
        {
            var backup = workspace.Enumerate(parent)
                .Where(entry => entry.Kind == RootedEntryKind.Directory && entry.Name.StartsWith(backupPrefix, StringComparison.Ordinal))
                .OrderByDescending(entry => entry.LastWriteTimeUtc)
                .FirstOrDefault(entry => IsExactLegacyPlaceholder(workspace, plan, entry.RelativePath));
            if (backup is null) return;

            try
            {
                workspace.Move(backup.RelativePath, destination);
            }
            catch (RootedFileSystemException ex) when (ex.Failure == RootedFileSystemFailure.Conflict
                && workspace.TryGetEntry(destination, out _))
            {
                // Another Route instance restored the same published placeholder first.
            }
        }
        catch (Exception ex) when (ex is RootedFileSystemException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Restoring interrupted workflow result replacement for {PlanId} failed.", plan.PlanId);
        }
    }

    private static string ReadGeneratedText(IRootedFileSystemSession workspace, string relativePath)
        => NormalizeGeneratedText(workspace.ReadAllText(relativePath));

    private static string NormalizeGeneratedText(string text)
        => text.TrimStart('\uFEFF').Replace("\r\n", "\n").TrimEnd();

    private void ReplaceDirectoryWithRollback(
        IRootedFileSystemSession workspace,
        string destination,
        string staging,
        string planId)
    {
        if (!workspace.TryGetEntry(destination, out _))
        {
            workspace.Move(staging, destination);
            return;
        }

        var backup = destination + ".backup-" + Guid.NewGuid().ToString("N");
        workspace.Move(destination, backup);
        try
        {
            workspace.Move(staging, destination);
        }
        catch
        {
            try
            {
                if (!workspace.TryGetEntry(destination, out _) && workspace.TryGetEntry(backup, out _)) workspace.Move(backup, destination);
            }
            catch (Exception rollbackEx) when (rollbackEx is RootedFileSystemException or UnauthorizedAccessException)
            {
                logger.LogError(rollbackEx, "Rolling back workflow result replacement for {PlanId} failed; the prior snapshot remains in secured storage.", planId);
            }
            throw;
        }

        try
        {
            workspace.Delete(backup, recursive: true);
        }
        catch (Exception cleanupEx) when (cleanupEx is RootedFileSystemException or UnauthorizedAccessException)
        {
            logger.LogWarning(cleanupEx, "Cleaning up prior workflow result snapshot for {PlanId} failed in secured storage.", planId);
        }
    }

    private static IReadOnlyDictionary<string, string> BuildNodeSummaries(
        WorkflowPlanArtifactSnapshot snapshot,
        IReadOnlyList<DelegationNodeEntity> resultNodes)
    {
        var summaries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in snapshot.Nodes.Values)
        {
            if (!string.IsNullOrWhiteSpace(node.Summary)) summaries[node.NodeId] = node.Summary;
        }
        foreach (var node in resultNodes)
        {
            if (summaries.ContainsKey(node.NodeId)) continue;
            var summary = WorkflowArtifactStore.Summarize(node.FinalText);
            if (!string.IsNullOrWhiteSpace(summary)) summaries[node.NodeId] = summary;
        }
        return summaries;
    }

    private static string BuildSummary(DelegationPlanEntity plan, IReadOnlyDictionary<string, string> nodeSummaries)
    {
        var result = new StringBuilder(BuildSummaryHeader(plan.Status));
        foreach (var (nodeId, summary) in nodeSummaries.OrderBy(x => x.Key, StringComparer.Ordinal))
            result.Append("## ").Append(nodeId).Append("\n\n").Append(summary).Append("\n\n");
        return result.ToString();
    }
    private static string BuildSummaryHeader(string status) => $"# Workflow result\n\nStatus: **{status}**\n\n";
    private static WorkspaceEntry ToEntry(WorkflowResultDocument plan, string basePath, OpenParrot.Shared.Filesystem.RootedEntry item)
    {
        var isDirectory = item.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory;
        var next = string.Join('/', [basePath, item.Name]);
        return new WorkspaceEntry(WorkspaceId, next, item.Name, isDirectory ? WorkspaceEntryKind.Directory : WorkspaceEntryKind.File,
            item.Length, item.LastWriteTimeUtc, isDirectory ? null : MediaType(item.Name), !isDirectory && IsEditableText(item.Name), plan.PlanId, plan.OwnerUserId, plan.Status, false, false);
    }
    private static bool IsEditableText(string path) => EditableExtensions.Contains(Path.GetExtension(path));
    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".md" or ".markdown" => "text/markdown",
        ".txt" or ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" => "text/plain",
        ".css" => "text/css",
        ".csv" => "text/csv",
        ".html" => "text/html",
        ".json" => "application/json",
        ".xml" => "text/xml",
        ".yaml" or ".yml" => "application/yaml",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream"
    };
    private static async Task<string> ResolveWorkflowNameAsync(RouteDbContext db, DelegationPlanEntity plan, CancellationToken ct)
        => string.IsNullOrWhiteSpace(plan.TemplateId) ? "Workflow run" : (await db.DelegationPlanTemplates.AsNoTracking().Where(x => x.TemplateId == plan.TemplateId).Select(x => x.Name).FirstOrDefaultAsync(ct)) ?? "Workflow run";
}
