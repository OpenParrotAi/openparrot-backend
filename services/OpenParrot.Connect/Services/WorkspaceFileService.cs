using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Filesystem;
using OpenParrot.Shared.Tools.Search;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.Connect.Services;

public sealed partial class WorkspaceFileService
{
    private const string ErasureTombstoneRoot = ".openparrot-erasure-tombstones";
    private const string VaultWorkspaceId = "vault";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly HashSet<string> PreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".css", ".csv", ".html", ".json", ".md", ".markdown", ".txt", ".ts", ".tsx", ".js", ".jsx", ".xml", ".yaml", ".yml"
    };
    private readonly IRootedFileSystem _fileSystem;
    private readonly string _quarantineRoot;
    private readonly string _workspaceRoot;
    private readonly OpenParrotCapacityPolicyOptions _policy;

    public WorkspaceFileService(IConfiguration config, IRootedFileSystem fileSystem, OpenParrotCapacityPolicyOptions policy)
    {
        _fileSystem = fileSystem;
        _policy = policy;
        _workspaceRoot = Path.GetFullPath(config["OpenParrot:Workspaces:Root"] ?? "/workspace");
        _quarantineRoot = Path.GetFullPath(config["OpenParrot:Workspaces:QuarantineRoot"] ?? "/data/connect/workspace-quarantine");
    }

    public void ProvisionWorkspace(UserWorkspaceProfile profile)
        => ProvisionWorkspace(profile.UserId, profile.WorkspaceId);

    public void ProvisionWorkspace(string userId, Guid workspaceId)
        => ProvisionWorkspace(userId, workspaceId.ToString("D"));

    private void ProvisionWorkspace(string userId, string workspaceId)
    {
        var relative = GetManagedWorkspaceRelativePath(userId, workspaceId);
        var staging = GetStagingWorkspaceRelativePath(relative);
        using var workspace = _fileSystem.OpenRoot(_workspaceRoot);
        RejectWorkspaceCreationIfErased(workspace, userId, relative, staging);
        if (workspace.TryGetEntry(relative, out var existing))
        {
            if (existing!.Kind != RootedEntryKind.Directory) throw new IOException("Workspace root exists as a file.");
            DeleteWorkspaceDirectoryIfPresent(workspace, staging);
            RejectWorkspaceCreationIfErased(workspace, userId, relative, staging);
            return;
        }

        if (workspace.TryGetEntry(staging, out var staged))
        {
            if (staged!.Kind != RootedEntryKind.Directory) throw new IOException("Workspace staging root exists as a file.");
        }
        else workspace.CreateDirectory(staging);

        // Erasure writes its durable fence before deleting the whole user tree. A
        // crash before this check can therefore leave only an unpublished staging
        // directory. The same-filesystem rename below is the single promotion point.
        RejectWorkspaceCreationIfErased(workspace, userId, relative, staging);
        try
        {
            workspace.Move(staging, relative);
        }
        catch (RootedFileSystemException ex) when (
            ex.Failure is RootedFileSystemFailure.Conflict or RootedFileSystemFailure.NotFound)
        {
            RejectWorkspaceCreationIfErased(workspace, userId, relative, staging);
            if (!workspace.TryGetEntry(relative, out existing)) throw;
            if (existing!.Kind != RootedEntryKind.Directory) throw new IOException("Workspace root exists as a file.");
            DeleteWorkspaceDirectoryIfPresent(workspace, staging);
        }

        // Best-effort immediate cleanup if erasure began at the promotion boundary.
        // If this process crashes here, erasure owns deletion of the promoted tree.
        RejectWorkspaceCreationIfErased(workspace, userId, relative, staging);
    }

    public void DeleteWorkspace(string userId, Guid workspaceId)
    {
        var relative = GetManagedWorkspaceRelativePath(userId, workspaceId.ToString("D"));
        var staging = GetStagingWorkspaceRelativePath(relative);
        using var workspace = _fileSystem.OpenRoot(_workspaceRoot);
        DeleteWorkspaceDirectoryIfPresent(workspace, staging);
        DeleteWorkspaceDirectoryIfPresent(workspace, relative);
    }

    public UserVaultProbeResult ProbeWorkspace(UserVaultProfile profile)
    {
        try
        {
            using var workspace = OpenWorkspace(profile);
            return new UserVaultProbeResult(true, true, true);
        }
        catch (WorkspaceAccessException ex) when (ex.StatusCode == StatusCodes.Status404NotFound)
        {
            return new UserVaultProbeResult(true, false, false);
        }
        catch (Exception ex) when (ex is WorkspaceAccessException or RootedFileSystemException or IOException or UnauthorizedAccessException)
        {
            return new UserVaultProbeResult(false, false, false, "Workspace storage is unavailable.");
        }
    }

    public void MoveWorkspace(UserWorkspaceProfile previous, UserWorkspaceProfile updated)
    {
        var sourceUserRoot = GetManagedUserRelativePath(previous.UserId);
        var targetUserRoot = GetManagedUserRelativePath(updated.UserId);
        // Managed workspace ownership is immutable. Keeping the move within one
        // hashed user root also makes its staged promotion a single-fence rename.
        if (!string.Equals(sourceUserRoot, targetUserRoot, StringComparison.Ordinal))
        {
            throw new WorkspaceAccessException(
                "Workspace ownership cannot be changed.",
                StatusCodes.Status400BadRequest);
        }

        var source = GetManagedWorkspaceRelativePath(previous.UserId, previous.WorkspaceId);
        var target = GetManagedWorkspaceRelativePath(updated.UserId, updated.WorkspaceId);
        var staging = GetStagingWorkspaceRelativePath(target);
        using var workspace = _fileSystem.OpenRoot(_workspaceRoot);
        RejectWorkspaceCreationIfErased(workspace, previous.UserId, source, target, staging);
        if (string.Equals(source, target, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
        if (workspace.TryGetEntry(target, out _)) throw new IOException("Workspace target already exists.");

        var sourceExists = workspace.TryGetEntry(source, out var sourceEntry);
        if (sourceExists && sourceEntry!.Kind != RootedEntryKind.Directory)
        {
            throw new IOException("Workspace source exists as a file.");
        }

        if (workspace.TryGetEntry(staging, out var stagingEntry))
        {
            if (stagingEntry!.Kind != RootedEntryKind.Directory) throw new IOException("Workspace staging root exists as a file.");
            if (sourceExists) throw new IOException("Workspace staging root already exists.");
        }
        else
        {
            try
            {
                if (sourceExists) workspace.Move(source, staging);
                else workspace.CreateDirectory(staging);
            }
            catch (RootedFileSystemException ex) when (
                ex.Failure is RootedFileSystemFailure.Conflict or RootedFileSystemFailure.NotFound)
            {
                RejectWorkspaceCreationIfErased(workspace, previous.UserId, source, staging);
                throw;
            }
        }

        RejectWorkspaceCreationIfErased(workspace, previous.UserId, staging);
        try
        {
            workspace.Move(staging, target);
        }
        catch (RootedFileSystemException ex) when (
            ex.Failure is RootedFileSystemFailure.Conflict or RootedFileSystemFailure.NotFound)
        {
            RejectWorkspaceCreationIfErased(workspace, previous.UserId, target, staging);
            if (!workspace.TryGetEntry(target, out var existing)) throw;
            if (existing!.Kind != RootedEntryKind.Directory) throw new IOException("Workspace target exists as a file.");
            DeleteWorkspaceDirectoryIfPresent(workspace, staging);
        }

        RejectWorkspaceCreationIfErased(workspace, previous.UserId, target, staging);
    }

    public string? QuarantineWorkspace(UserWorkspaceProfile profile)
    {
        var source = GetManagedWorkspaceRelativePath(profile.UserId, profile.WorkspaceId);
        using var workspace = _fileSystem.OpenRoot(_workspaceRoot);
        if (!workspace.TryGetEntry(source, out _)) return null;
        var quarantineParent = Path.GetDirectoryName(_quarantineRoot)
            ?? throw new WorkspaceAccessException("Quarantine root is invalid.", StatusCodes.Status500InternalServerError);
        using (var parent = _fileSystem.OpenRoot(quarantineParent))
        {
            var quarantineName = Path.GetFileName(_quarantineRoot);
            if (!parent.TryGetEntry(quarantineName, out _)) parent.CreateDirectory(quarantineName);
        }
        using var quarantine = _fileSystem.OpenRoot(_quarantineRoot);
        var target = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
        CopyTree(workspace, source, quarantine, target);
        workspace.Delete(source, recursive: true);
        return Path.Combine(_quarantineRoot, target);
    }

    public void RestoreQuarantinedWorkspace(string quarantinePath, UserWorkspaceProfile profile)
    {
        var target = GetManagedWorkspaceRelativePath(profile.UserId, profile.WorkspaceId);
        var staging = GetStagingWorkspaceRelativePath(target);
        var quarantineRelative = GetQuarantineRelativePath(quarantinePath);
        using var quarantine = _fileSystem.OpenRoot(_quarantineRoot);
        if (!quarantine.TryGetEntry(quarantineRelative, out _)) return;
        using var workspace = _fileSystem.OpenRoot(_workspaceRoot);
        RejectWorkspaceCreationIfErased(workspace, profile.UserId, target, staging);
        if (workspace.TryGetEntry(target, out _)) throw new IOException("Workspace target already exists.");
        DeleteWorkspaceDirectoryIfPresent(workspace, staging);
        try
        {
            CopyTree(quarantine, quarantineRelative, workspace, staging);
        }
        catch (RootedFileSystemException)
        {
            RejectWorkspaceCreationIfErased(workspace, profile.UserId, target, staging);
            throw;
        }

        RejectWorkspaceCreationIfErased(workspace, profile.UserId, target, staging);
        try
        {
            workspace.Move(staging, target);
        }
        catch (RootedFileSystemException ex) when (
            ex.Failure is RootedFileSystemFailure.Conflict or RootedFileSystemFailure.NotFound)
        {
            RejectWorkspaceCreationIfErased(workspace, profile.UserId, target, staging);
            throw;
        }
        RejectWorkspaceCreationIfErased(workspace, profile.UserId, target, staging);
        quarantine.Delete(quarantineRelative, recursive: true);
    }

    public void DeleteQuarantinedWorkspace(string? quarantinePath)
    {
        if (string.IsNullOrWhiteSpace(quarantinePath)) return;
        using var quarantine = _fileSystem.OpenRoot(_quarantineRoot);
        var relative = GetQuarantineRelativePath(quarantinePath);
        if (quarantine.TryGetEntry(relative, out _)) quarantine.Delete(relative, recursive: true);
    }

    public void EraseUserWorkspaces(string userId)
    {
        var normalizedUserId = userId.Trim().Normalize().ToLowerInvariant();
        if (normalizedUserId.Length == 0) throw new ArgumentException("User ID is required.", nameof(userId));
        var userStorageKey = CreateUserStorageKey(normalizedUserId);
        var relative = $"users/{userStorageKey}";
        var tombstone = $"{ErasureTombstoneRoot}/{userStorageKey}.tombstone";
        using var workspace = _fileSystem.OpenRoot(_workspaceRoot);
        workspace.WriteAllText(tombstone, string.Empty, overwrite: true, Utf8NoBom);
        try
        {
            if (workspace.TryGetEntry(relative, out _)) workspace.Delete(relative, recursive: true);
        }
        catch (RootedFileSystemException ex) when (ex.Failure == RootedFileSystemFailure.NotFound)
        {
            // Concurrent or repeated erasure already removed the exact user tree.
        }
    }

    private static string GetManagedWorkspaceRelativePath(string userId, string workspaceId)
    {
        if (!Guid.TryParseExact(workspaceId, "D", out var parsedWorkspaceId))
        {
            throw new WorkspaceAccessException("Workspace ID must be an immutable UUID.", StatusCodes.Status400BadRequest);
        }

        return $"{GetManagedUserRelativePath(userId)}/{parsedWorkspaceId:D}";
    }

    private static string GetManagedUserRelativePath(string userId)
    {
        var normalizedUserId = userId.Trim().Normalize().ToLowerInvariant();
        if (normalizedUserId.Length == 0)
        {
            throw new WorkspaceAccessException("Workspace user ID is required.", StatusCodes.Status400BadRequest);
        }

        return $"users/{CreateUserStorageKey(normalizedUserId)}";
    }

    private static string GetErasureTombstoneRelativePath(string userId)
    {
        var userRelativePath = GetManagedUserRelativePath(userId);
        return $"{ErasureTombstoneRoot}/{userRelativePath["users/".Length..]}.tombstone";
    }

    private static string GetStagingWorkspaceRelativePath(string workspaceRelativePath)
    {
        var separator = workspaceRelativePath.LastIndexOf('/');
        return $"{workspaceRelativePath[..separator]}/.staging-{workspaceRelativePath[(separator + 1)..]}";
    }

    private static string CreateUserStorageKey(string normalizedUserId)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUserId));
        return $"user-{Convert.ToHexString(digest).ToLowerInvariant()}";
    }

    private static void RejectWorkspaceCreationIfErased(
        IRootedFileSystemSession workspace,
        string userId,
        params string[] workspaceRelativePaths)
    {
        var tombstone = GetErasureTombstoneRelativePath(userId);
        if (!workspace.TryGetEntry(tombstone, out _)) return;

        // The marker denotes permanent erasure for this user ID. Remove the whole
        // hashed user root as well as any explicitly supplied cross-user staging
        // path so a losing race cannot leave even an empty recreated user tree.
        DeleteFencedEntryIfPresent(workspace, GetManagedUserRelativePath(userId));
        foreach (var workspaceRelativePath in workspaceRelativePaths)
        {
            DeleteFencedEntryIfPresent(workspace, workspaceRelativePath);
        }

        throw new WorkspaceAccessException(
            "Workspace provisioning is fenced because the user has been erased.",
            StatusCodes.Status409Conflict);
    }

    private static void DeleteFencedEntryIfPresent(
        IRootedFileSystemSession workspace,
        string relativePath)
    {
        if (!workspace.TryGetEntry(relativePath, out var existing)) return;
        try
        {
            workspace.Delete(relativePath, recursive: existing!.Kind == RootedEntryKind.Directory);
        }
        catch (RootedFileSystemException ex) when (ex.Failure == RootedFileSystemFailure.NotFound)
        {
            // Concurrent erasure already removed this fenced entry.
        }
    }

    private static void DeleteWorkspaceDirectoryIfPresent(
        IRootedFileSystemSession workspace,
        string workspaceRelativePath)
    {
        if (!workspace.TryGetEntry(workspaceRelativePath, out var existing)) return;
        if (existing!.Kind != RootedEntryKind.Directory) throw new IOException("Workspace root exists as a file.");
        try
        {
            workspace.Delete(workspaceRelativePath, recursive: true);
        }
        catch (RootedFileSystemException ex) when (ex.Failure == RootedFileSystemFailure.NotFound)
        {
            // A concurrent retry or erasure already removed this exact directory.
        }
    }

    private string ResolveManagedWorkspaceRoot(UserVaultProfile profile)
        => Path.Combine(_workspaceRoot, GetManagedWorkspaceRelativePath(profile.UserId, profile.WorkspaceId));

    private string GetQuarantineRelativePath(string path)
    {
        var root = Path.TrimEndingDirectorySeparator(_quarantineRoot);
        var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new WorkspaceAccessException("Quarantine path is outside its managed root.", StatusCodes.Status403Forbidden);
        }
        return Path.GetRelativePath(root, candidate).Replace('\\', '/');
    }

    private static void CopyTree(IRootedFileSystemSession source, string sourceRoot, IRootedFileSystemSession destination, string destinationRoot)
    {
        destination.CreateDirectory(destinationRoot);
        foreach (var entry in source.Enumerate(sourceRoot, recursive: true))
        {
            var suffix = entry.RelativePath[sourceRoot.Length..].TrimStart('/');
            var target = string.IsNullOrEmpty(suffix) ? destinationRoot : $"{destinationRoot}/{suffix}";
            if (entry.Kind == RootedEntryKind.Directory)
            {
                destination.CreateDirectory(target);
                continue;
            }
            destination.WriteFile(target, overwrite: false, output =>
            {
                using var input = source.OpenRead(entry.RelativePath);
                input.CopyTo(output);
            });
        }
    }

    public IReadOnlyList<WorkspaceProfile> ListProfiles(UserVaultProfile? vaultProfile)
    {
        if (vaultProfile is null || !vaultProfile.Enabled)
        {
            return [];
        }

        return [ToWorkspaceProfile(vaultProfile)];
    }

    public IReadOnlyList<WorkspaceProfile> ListProfiles(IReadOnlyList<UserWorkspaceProfile> workspaceProfiles)
        => workspaceProfiles
            .Where(profile => profile.Enabled)
            .Select(ToWorkspaceProfile)
            .ToArray();

    public WorkspaceDirectoryListing ListDirectory(UserVaultProfile profile, string workspaceId, string? relativePath)
    {
        EnsureWorkspace(profile, workspaceId);
        using var session = OpenWorkspace(profile);
        var resolved = ResolveWorkspacePath(profile, relativePath, requireExisting: true, session);
        var directory = session.GetEntry(resolved.RelativePath, allowRoot: true);
        if (directory.Kind != RootedEntryKind.Directory)
        {
            throw new WorkspaceAccessException("Workspace path is not a directory.", StatusCodes.Status400BadRequest);
        }

        var entries = session.Enumerate(resolved.RelativePath)
            .Select(entry => ToWorkspaceEntry(profile, workspaceId, entry))
            .Where(entry => entry is not null)
            .Select(entry => entry!)
            .OrderByDescending(entry => entry.Kind == WorkspaceEntryKind.Directory)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new WorkspaceDirectoryListing(workspaceId, resolved.RelativePath, entries);
    }

    public WorkspaceFolderListResponse ListFolders(UserVaultProfile profile, string workspaceId, string? query, int? maxResults, CancellationToken cancellationToken = default)
    {
        EnsureWorkspace(profile, workspaceId);
        using var session = OpenWorkspace(profile);
        var root = ResolveWorkspacePath(profile, null, requireExisting: true, session);
        var rootEntry = session.GetEntry(null, allowRoot: true);

        var trimmedQuery = query?.Trim();
        var limit = Math.Clamp(maxResults ?? 500, 1, 1000);
        var folders = new List<WorkspaceEntry>
        {
            new(workspaceId, string.Empty, "Root", WorkspaceEntryKind.Directory, null, rootEntry.LastWriteTimeUtc, null, false)
        };

        foreach (var folderEntry in session.Enumerate(null, recursive: true).Where(entry => entry.Kind == RootedEntryKind.Directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (folders.Count >= limit)
            {
                break;
            }

            var entry = ToWorkspaceEntry(profile, workspaceId, folderEntry);
            if (entry is null || entry.Kind != WorkspaceEntryKind.Directory)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(trimmedQuery)
                && !entry.Name.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)
                && !entry.Path.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            folders.Add(entry);
        }

        return new WorkspaceFolderListResponse(
            workspaceId,
            string.IsNullOrWhiteSpace(trimmedQuery) ? null : trimmedQuery,
            folders
                .OrderBy(folder => string.IsNullOrEmpty(folder.Path) ? 0 : 1)
                .ThenBy(folder => folder.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }

    public async Task<WorkspaceFileDownload> DownloadFileAsync(
        UserVaultProfile profile, string workspaceId, string path, CancellationToken cancellationToken)
    {
        EnsureWorkspace(profile, workspaceId);
        using var session = OpenWorkspace(profile);
        try
        {
            var resolved = ResolveWorkspacePath(profile, path, requireExisting: true, session);
            if (IsHiddenWorkspaceFile(Path.GetFileName(resolved.RelativePath)))
                throw new WorkspaceAccessException("Workspace file is unavailable for download.", StatusCodes.Status403Forbidden);
            await using var stream = session.OpenRead(resolved.RelativePath, out var info);
            if (info.Length > WorkspaceDownloads.MaxBytes) throw new WorkspaceDownloadLimitException();
            return new(WorkspaceDownloads.SafeName(info.Name), await WorkspaceDownloads.ReadAsync(stream, cancellationToken));
        }
        catch (RootedFileSystemException ex) { throw ToWorkspaceAccessException(ex); }
        catch (WorkspaceDownloadLimitException ex) { throw new WorkspaceAccessException(ex.Message, StatusCodes.Status413PayloadTooLarge); }
    }

    public WorkspaceFilePreview PreviewFile(UserVaultProfile profile, string workspaceId, string? relativePath)
    {
        EnsureWorkspace(profile, workspaceId);
        using var session = OpenWorkspace(profile);
        var preview = PreviewFile(profile, workspaceId, relativePath, session);
        return preview with { Version = preview.Text is not null && !preview.Truncated ? ProjectText.Hash(preview.Text) : null };
    }

    private WorkspaceFilePreview PreviewFile(UserVaultProfile profile, string workspaceId, string? relativePath, IRootedFileSystemSession session)
    {
        var resolved = ResolveWorkspacePath(profile, relativePath, requireExisting: true, session);
        Stream stream;
        RootedEntry fileInfo;
        try
        {
            stream = session.OpenRead(resolved.RelativePath, out fileInfo);
        }
        catch (RootedFileSystemException ex)
        {
            throw ToWorkspaceAccessException(ex);
        }
        using (stream)
        {

            var extension = Path.GetExtension(fileInfo.Name);
            if (!IsPreviewable(extension))
            {
                return new WorkspaceFilePreview(
                    workspaceId,
                    resolved.RelativePath,
                    fileInfo.Name,
                    ResolveContentType(extension),
                    fileInfo.Length ?? 0,
                    fileInfo.LastWriteTimeUtc,
                    Truncated: false,
                    Text: null);
            }

            var readLength = (int)Math.Min(fileInfo.Length ?? 0, _policy.WorkspacePreviewBytes + 1L);
            var buffer = new byte[readLength];
            var bytesRead = stream.Read(buffer, 0, readLength);
            var truncated = bytesRead > _policy.WorkspacePreviewBytes;
            var textLength = truncated ? checked((int)_policy.WorkspacePreviewBytes) : bytesRead;
            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, textLength);

            return new WorkspaceFilePreview(
                workspaceId,
                resolved.RelativePath,
                fileInfo.Name,
                ResolveContentType(extension),
                fileInfo.Length ?? 0,
                fileInfo.LastWriteTimeUtc,
                truncated,
                text,
                Version: truncated ? null : ProjectText.Hash(text));
        }
    }

    public async Task<WorkspaceSearchResponse> SearchAsync(
        UserVaultProfile profile,
        string workspaceId,
        string query,
        int? maxResults,
        string? path = null,
        CancellationToken cancellationToken = default)
    {
        EnsureWorkspace(profile, workspaceId);
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new WorkspaceAccessException("query is required.", StatusCodes.Status400BadRequest);
        }

        var limit = Math.Clamp(maxResults ?? 20, 1, 50);
        var needle = query.Trim();
        using var session = OpenWorkspace(profile);
        var root = ResolveWorkspacePath(profile, path, requireExisting: true, session);
        var rootEntry = session.GetEntry(root.RelativePath, allowRoot: true);
        if (rootEntry.Kind != RootedEntryKind.Directory)
        {
            throw new WorkspaceAccessException("Workspace search path is not a directory.", StatusCodes.Status400BadRequest);
        }
        var results = new List<WorkspaceSearchResult>();
        foreach (var entry in session.Enumerate(root.RelativePath, recursive: true).Where(entry => entry.Kind == RootedEntryKind.File).Take(_policy.WorkspaceSearchCandidateCount))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.Count >= limit) break;
            if (IsDenied(profile, entry.RelativePath) || IsHiddenWorkspaceFile(entry.Name)) continue;

            var extension = Path.GetExtension(entry.Name);
            var maxBytes = _policy.WorkspaceSearchFileBytes;
            if (!IsPreviewable(extension) || (entry.Length ?? 0) > maxBytes) continue;

            string text;
            try
            {
                text = await session.ReadAllTextAsync(entry.RelativePath, cancellationToken).ConfigureAwait(false);
            }
            catch (RootedFileSystemException)
            {
                continue;
            }

            int? lineNumber = null;
            string? snippet = null;
            var lines = text.Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                if (!lines[index].Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
                lineNumber = index + 1;
                snippet = TrimSnippet(lines[index]);
                break;
            }

            if (snippet is null && entry.RelativePath.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                snippet = entry.RelativePath;
            }
            if (snippet is null) continue;

            results.Add(new WorkspaceSearchResult(
                workspaceId,
                entry.RelativePath,
                entry.Name,
                lineNumber,
                snippet,
                entry.LastWriteTimeUtc,
                entry.Length ?? 0));
        }

        return new WorkspaceSearchResponse(workspaceId, query, results);
    }

    public WorkspaceFilePreview SaveFile(UserVaultProfile profile, string workspaceId, WorkspaceFileSaveRequest request)
    {
        using var mutationLock = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        EnsureWorkspace(profile, workspaceId);
        EnsureWriteAllowed(profile, request.Path);

        using var session = OpenWorkspace(profile);
        var resolved = ResolveWorkspacePath(profile, request.Path, requireExisting: true, session);
        var fileInfo = session.GetEntry(resolved.RelativePath);
        if (fileInfo.Kind != RootedEntryKind.File)
        {
            throw new WorkspaceAccessException("Workspace path is not a file.", StatusCodes.Status400BadRequest);
        }

        var extension = Path.GetExtension(fileInfo.Name);
        if (!IsPreviewable(extension))
        {
            throw new WorkspaceAccessException("Workspace file type cannot be edited.", StatusCodes.Status400BadRequest);
        }

        if (request.ExpectedVersion is not null)
        {
            var current = PreviewFile(profile, workspaceId, request.Path, session);
            if (current.Text is null || current.Truncated || ProjectText.Hash(current.Text) != request.ExpectedVersion)
                throw new WorkspaceAccessException("This file changed after it was opened. Reload before saving.", StatusCodes.Status409Conflict);
        }

        var text = request.Text ?? string.Empty;

        if (string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase))
        {
            ValidateJsonText(text);
        }

        EnsureWriteCapacity(profile, Utf8NoBom.GetByteCount(text));
        session.WriteAllText(resolved.RelativePath, text, overwrite: true, Utf8NoBom);
        return PreviewFile(profile, workspaceId, resolved.RelativePath, session);
    }

    public WorkspaceFilePreview WriteTextFile(
        UserVaultProfile profile,
        string workspaceId,
        string? relativePath,
        string text,
        bool overwrite,
        out bool existed,
        string? projectFolder = null)
    {
        using var mutationLock = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        EnsureWorkspace(profile, workspaceId);
        using var session = OpenWorkspace(profile);
        if (projectFolder is not null)
            relativePath = ResolveProjectWritePath(profile, session, projectFolder, relativePath!, overwrite);
        EnsureWriteAllowed(profile, relativePath);
        var resolved = ResolveWorkspacePath(profile, relativePath, requireExisting: false, session);
        var fileName = Path.GetFileName(resolved.RelativePath);
        var extension = Path.GetExtension(fileName);
        if (!IsPreviewable(extension))
        {
            throw new WorkspaceAccessException("Workspace file type cannot be edited.", StatusCodes.Status400BadRequest);
        }

        var parentPath = GetParentRelativePath(resolved.RelativePath);
        if (projectFolder is not null) EnsureProjectWriteParents(profile, session, projectFolder, resolved.RelativePath);
        if (!session.TryGetEntry(parentPath, out var parent, allowRoot: true))
        {
            throw new WorkspaceAccessException("Workspace parent folder was not found.", StatusCodes.Status404NotFound);
        }
        if (parent!.Kind != RootedEntryKind.Directory)
        {
            throw new WorkspaceAccessException("Workspace parent path is not a directory.", StatusCodes.Status400BadRequest);
        }

        existed = session.TryGetEntry(resolved.RelativePath, out var existing);
        if (existed && existing!.Kind != RootedEntryKind.File)
        {
            throw new WorkspaceAccessException("Workspace path is not a file.", StatusCodes.Status400BadRequest);
        }
        if (existed && !overwrite)
        {
            throw new WorkspaceAccessException("A file with this path already exists.", StatusCodes.Status409Conflict);
        }

        if (string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase))
        {
            ValidateJsonText(text);
        }

        var bytes = Utf8NoBom.GetByteCount(text);
        var additionalBytes = Math.Max(0L, bytes - (existing?.Length ?? 0L));
        EnsureWriteCapacity(profile, additionalBytes);
        session.WriteAllText(resolved.RelativePath, text, overwrite, Utf8NoBom);

        if (!existed && IsMarkdownFileName(fileName) && !IsIndexFile(fileName))
        {
            UpdateIndexFile(profile, session, parentPath, fileName);
        }

        return PreviewFile(profile, workspaceId, resolved.RelativePath, session);
    }

    public async Task<WorkspaceFilePreview> AppendTextFileAsync(
        UserVaultProfile profile,
        string workspaceId,
        string path,
        string content,
        bool prepend,
        CancellationToken cancellationToken)
    {
        using var mutationLock = await WorkspaceMutationLock.EnterAsync(profile.UserId, profile.WorkspaceId, cancellationToken);
        EnsureWorkspace(profile, workspaceId);
        EnsureWriteAllowed(profile, path);
        if (!path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            throw new WorkspaceAccessException("Only Markdown notes can be appended.", StatusCodes.Status400BadRequest);
        if (Utf8NoBom.GetByteCount(content) > _policy.WorkspaceImportTextBytes)
            throw new WorkspaceAccessException("Appended content is too large.", StatusCodes.Status400BadRequest);

        EnsureWriteCapacity(profile, Utf8NoBom.GetByteCount(content));
        using var session = OpenWorkspace(profile);
        var resolved = ResolveWorkspacePath(profile, path, requireExisting: true, session);
        if (session.GetEntry(resolved.RelativePath).Kind != RootedEntryKind.File)
            throw new WorkspaceAccessException("Workspace path is not a file.", StatusCodes.Status400BadRequest);
        await session.AppendAllTextAsync(resolved.RelativePath, content, prepend, cancellationToken: cancellationToken);
        return PreviewFile(profile, workspaceId, resolved.RelativePath, session);
    }

    public WorkspaceFilePreview CreateMarkdownFile(UserVaultProfile profile, string workspaceId, WorkspaceFileCreateRequest request)
    {
        using var mutationLock = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        EnsureWorkspace(profile, workspaceId);
        EnsureWriteAllowed(profile, request.FolderPath);

        using var session = OpenWorkspace(profile);
        var folder = ResolveWorkspacePath(profile, request.FolderPath, requireExisting: true, session);
        if (session.GetEntry(folder.RelativePath, allowRoot: true).Kind != RootedEntryKind.Directory)
        {
            throw new WorkspaceAccessException("Workspace path is not a directory.", StatusCodes.Status400BadRequest);
        }

        var createKind = NormalizeCreateKind(request.Kind);
        var fileName = createKind switch
        {
            WorkspaceCreateKind.Json => NormalizeFileName(request.Name, ".json"),
            WorkspaceCreateKind.Text => NormalizeFileName(request.Name, ".txt"),
            _ => NormalizeMarkdownFileName(request.Name)
        };
        if (!IsPreviewable(Path.GetExtension(fileName)))
            throw new WorkspaceAccessException("Workspace file type cannot be created.", StatusCodes.Status400BadRequest);
        var relativePath = string.IsNullOrEmpty(folder.RelativePath) ? fileName : $"{folder.RelativePath}/{fileName}";
        EnsureWriteAllowed(profile, relativePath);

        var target = ResolveWorkspacePath(profile, relativePath, requireExisting: false, session);
        if (session.TryGetEntry(target.RelativePath, out _))
        {
            throw new WorkspaceAccessException("A file with this name already exists in the folder.", StatusCodes.Status409Conflict);
        }

        var text = request.Text;

        if (createKind == WorkspaceCreateKind.Json)
        {
            text ??= "{}";
            ValidateJsonText(text);
        }
        else if (createKind == WorkspaceCreateKind.Text)
        {
            text ??= string.Empty;
        }
        else if (text is null)
        {
            var title = CreateDisplayTitle(fileName);
            text = string.IsNullOrWhiteSpace(title) ? string.Empty : $"# {title}{Environment.NewLine}";
        }

        EnsureWriteCapacity(profile, Utf8NoBom.GetByteCount(text));
        session.WriteAllText(target.RelativePath, text, overwrite: false, Utf8NoBom);
        if (createKind == WorkspaceCreateKind.Markdown)
        {
            UpdateIndexFile(profile, session, folder.RelativePath, fileName);
        }

        return PreviewFile(profile, workspaceId, target.RelativePath, session);
    }

    public WorkspaceEntry CreateFolder(UserVaultProfile profile, string workspaceId, WorkspaceFolderCreateRequest request, string? projectFolder = null)
    {
        using var mutationLock = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        EnsureWorkspace(profile, workspaceId);
        using var session = OpenWorkspace(profile);
        if (projectFolder is not null)
        {
            var requested = string.IsNullOrEmpty(request.FolderPath) ? request.Name : request.FolderPath + "/" + request.Name;
            var mapped = ResolveProjectWritePath(profile, session, projectFolder, requested, false);
            EnsureProjectWriteParents(profile, session, projectFolder, mapped);
            request = new(GetParentRelativePath(mapped), Path.GetFileName(mapped));
        }
        EnsureWriteAllowed(profile, request.FolderPath);
        var folder = ResolveWorkspacePath(profile, request.FolderPath, requireExisting: true, session);
        if (session.GetEntry(folder.RelativePath, allowRoot: true).Kind != RootedEntryKind.Directory)
        {
            throw new WorkspaceAccessException("Workspace path is not a directory.", StatusCodes.Status400BadRequest);
        }

        var folderName = NormalizeFolderName(request.Name);
        var relativePath = string.IsNullOrEmpty(folder.RelativePath) ? folderName : $"{folder.RelativePath}/{folderName}";
        EnsureWriteAllowed(profile, relativePath);

        var target = ResolveWorkspacePath(profile, relativePath, requireExisting: false, session);
        if (session.TryGetEntry(target.RelativePath, out _))
        {
            throw new WorkspaceAccessException("A folder or file with this name already exists in the folder.", StatusCodes.Status409Conflict);
        }

        session.CreateDirectory(target.RelativePath);
        return ToWorkspaceEntry(profile, workspaceId, session.GetEntry(target.RelativePath))
            ?? throw new WorkspaceAccessException("Workspace folder could not be created.", StatusCodes.Status400BadRequest);
    }

    public WorkspaceEntry RenameEntry(UserVaultProfile profile, string workspaceId, WorkspaceEntryRenameRequest request)
    {
        using var mutationLock = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        EnsureWorkspace(profile, workspaceId);
        using var session = OpenWorkspace(profile);
        var source = ResolveWorkspacePath(profile, request.Path, requireExisting: true, session);
        if (string.IsNullOrEmpty(source.RelativePath))
        {
            throw new WorkspaceAccessException("Workspace root cannot be renamed.", StatusCodes.Status400BadRequest);
        }

        EnsureWriteAllowed(profile, source.RelativePath);
        var parentRelativePath = GetParentRelativePath(source.RelativePath);
        var parent = ResolveWorkspacePath(profile, parentRelativePath, requireExisting: true, session);
        var sourceEntry = session.GetEntry(source.RelativePath);
        var isDirectory = sourceEntry.Kind == RootedEntryKind.Directory;
        var newName = isDirectory
            ? NormalizeFolderName(request.Name)
            : NormalizeFileName(request.Name, Path.GetExtension(source.RelativePath));
        var targetRelativePath = string.IsNullOrEmpty(parent.RelativePath) ? newName : $"{parent.RelativePath}/{newName}";
        EnsureWriteAllowed(profile, targetRelativePath);

        var target = ResolveWorkspacePath(profile, targetRelativePath, requireExisting: false, session);
        if (session.TryGetEntry(target.RelativePath, out _))
        {
            throw new WorkspaceAccessException("A folder or file with this name already exists in the folder.", StatusCodes.Status409Conflict);
        }

        session.Move(source.RelativePath, target.RelativePath);
        if (!isDirectory)
        {
            if (IsMarkdownFileName(Path.GetFileName(source.RelativePath)) || IsMarkdownFileName(newName))
            {
                RemoveIndexReference(session, parent.RelativePath, Path.GetFileName(source.RelativePath));
                UpdateIndexFile(profile, session, parent.RelativePath, newName);
            }
        }

        return ToWorkspaceEntry(profile, workspaceId, session.GetEntry(target.RelativePath))
            ?? throw new WorkspaceAccessException("Workspace entry could not be renamed.", StatusCodes.Status400BadRequest);
    }

    public WorkspaceEntry MoveEntry(UserVaultProfile profile, string workspaceId, WorkspaceEntryMoveRequest request)
    {
        using var mutationLock = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        EnsureWorkspace(profile, workspaceId);
        using var session = OpenWorkspace(profile);
        var source = ResolveWorkspacePath(profile, request.Path, requireExisting: true, session);
        if (string.IsNullOrEmpty(source.RelativePath))
        {
            throw new WorkspaceAccessException("Workspace root cannot be moved.", StatusCodes.Status400BadRequest);
        }

        if (session.GetEntry(source.RelativePath).Kind != RootedEntryKind.File)
        {
            throw new WorkspaceAccessException("Only files can be moved.", StatusCodes.Status400BadRequest);
        }

        EnsureWriteAllowed(profile, source.RelativePath);
        var destinationFolder = ResolveWorkspacePath(profile, request.DestinationFolderPath, requireExisting: true, session);
        if (session.GetEntry(destinationFolder.RelativePath, allowRoot: true).Kind != RootedEntryKind.Directory)
        {
            throw new WorkspaceAccessException("Destination folder was not found.", StatusCodes.Status404NotFound);
        }

        EnsureWriteAllowed(profile, destinationFolder.RelativePath);
        var fileName = Path.GetFileName(source.RelativePath);
        var targetRelativePath = string.IsNullOrEmpty(destinationFolder.RelativePath)
            ? fileName
            : $"{destinationFolder.RelativePath}/{fileName}";
        if (string.Equals(source.RelativePath, targetRelativePath, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceAccessException("File is already in the selected folder.", StatusCodes.Status409Conflict);
        }

        EnsureWriteAllowed(profile, targetRelativePath);
        var target = ResolveWorkspacePath(profile, targetRelativePath, requireExisting: false, session);
        if (session.TryGetEntry(target.RelativePath, out _))
        {
            throw new WorkspaceAccessException("A file or folder with this name already exists in the destination folder.", StatusCodes.Status409Conflict);
        }

        var sourceParent = ResolveWorkspacePath(profile, GetParentRelativePath(source.RelativePath), requireExisting: true, session);
        session.Move(source.RelativePath, target.RelativePath);
        if (IsMarkdownFileName(fileName))
        {
            RemoveIndexReference(session, sourceParent.RelativePath, fileName);
            UpdateIndexFile(profile, session, destinationFolder.RelativePath, fileName);
        }

        return ToWorkspaceEntry(profile, workspaceId, session.GetEntry(target.RelativePath))
            ?? throw new WorkspaceAccessException("Workspace entry could not be moved.", StatusCodes.Status400BadRequest);
    }

    public void DeleteEntry(UserVaultProfile profile, string workspaceId, WorkspaceEntryDeleteRequest request)
    {
        var picturePath = NormalizeRelativePath(request.Path);
        if (picturePath.StartsWith(Pictures + "/", StringComparison.OrdinalIgnoreCase) && picturePath.Count(c => c == '/') == 1)
        {
            DeletePicture(profile, workspaceId, picturePath[(Pictures.Length + 1)..]);
            return;
        }
        using var mutationLock = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        EnsureWorkspace(profile, workspaceId);
        using var session = OpenWorkspace(profile);
        var resolved = ResolveWorkspacePath(profile, request.Path, requireExisting: true, session);
        if (string.IsNullOrEmpty(resolved.RelativePath))
        {
            throw new WorkspaceAccessException("Workspace root cannot be deleted.", StatusCodes.Status400BadRequest);
        }

        EnsureWriteAllowed(profile, resolved.RelativePath);
        var entry = session.GetEntry(resolved.RelativePath);
        if (entry.Kind == RootedEntryKind.File)
        {
            session.Delete(resolved.RelativePath);
            var parent = ResolveWorkspacePath(profile, GetParentRelativePath(resolved.RelativePath), requireExisting: true, session);
            RemoveIndexReference(session, parent.RelativePath, Path.GetFileName(resolved.RelativePath));
            return;
        }

        if (entry.Kind != RootedEntryKind.Directory)
        {
            throw new WorkspaceAccessException("Workspace path was not found.", StatusCodes.Status404NotFound);
        }

        if (!request.Recursive && session.Enumerate(resolved.RelativePath).Count > 0)
        {
            throw new WorkspaceAccessException("Folder is not empty. Recursive deletion is required.", StatusCodes.Status400BadRequest);
        }

        session.Delete(resolved.RelativePath, recursive: request.Recursive);
    }

    public WorkspaceFilePreview ImportMarkdownFile(UserVaultProfile profile, string workspaceId, WorkspaceMarkdownImportRequest request)
    {
        EnsureWorkspace(profile, workspaceId);
        EnsureWriteAllowed(profile, request.FolderPath);

        if (!request.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && !request.FileName.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceAccessException("Only Markdown files can be imported.", StatusCodes.Status400BadRequest);
        }

        if (Utf8NoBom.GetByteCount(request.Text ?? string.Empty) > _policy.WorkspaceImportTextBytes)
        {
            throw new WorkspaceAccessException("Markdown import is too large.", StatusCodes.Status400BadRequest);
        }

        using var session = OpenWorkspace(profile);
        var folder = ResolveWorkspacePath(profile, request.FolderPath, requireExisting: true, session);
        if (session.GetEntry(folder.RelativePath, allowRoot: true).Kind != RootedEntryKind.Directory)
        {
            throw new WorkspaceAccessException("Workspace path is not a directory.", StatusCodes.Status400BadRequest);
        }

        var fileName = NormalizeMarkdownFileName(request.FileName);
        var relativePath = string.IsNullOrEmpty(folder.RelativePath) ? fileName : $"{folder.RelativePath}/{fileName}";
        EnsureWriteAllowed(profile, relativePath);

        var target = ResolveWorkspacePath(profile, relativePath, requireExisting: false, session);
        if (session.TryGetEntry(target.RelativePath, out _))
        {
            throw new WorkspaceAccessException("A file with this name already exists in the folder.", StatusCodes.Status409Conflict);
        }

        EnsureWriteCapacity(profile, Utf8NoBom.GetByteCount(request.Text ?? string.Empty));
        session.WriteAllText(target.RelativePath, request.Text ?? string.Empty, overwrite: false, Utf8NoBom);
        UpdateIndexFile(profile, session, folder.RelativePath, fileName);
        return PreviewFile(profile, workspaceId, target.RelativePath, session);
    }

    private void EnsureWriteCapacity(UserVaultProfile profile, long requestedBytes)
    {
        var workspacePath = ResolveManagedWorkspaceRoot(profile);
        var currentBytes = Directory.Exists(workspacePath)
            ? Directory.EnumerateFiles(workspacePath, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length)
            : 0L;
        if (requestedBytes < 0 || currentBytes > _policy.PerUserWorkspaceBytes - requestedBytes)
            throw new WorkspaceAccessException("The per-user workspace quota is exhausted.", StatusCodes.Status507InsufficientStorage);

        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_workspaceRoot))!);
        var percentageReserve = checked(drive.TotalSize * _policy.GlobalWriteReservePercent / 100);
        var reserve = Math.Max(_policy.GlobalWriteReserveBytes, percentageReserve);
        if (drive.AvailableFreeSpace - requestedBytes < reserve)
            throw new WorkspaceAccessException("Workspace writes are temporarily blocked by the configured storage reserve.", StatusCodes.Status507InsufficientStorage);
    }

    private static WorkspaceProfile ToWorkspaceProfile(UserVaultProfile profile)
        => new(
            VaultWorkspaceId,
            "Personal Vault",
            profile.UserId,
            profile.AccessMode,
            "vault",
            !string.Equals(profile.AccessMode, "readWrite", StringComparison.OrdinalIgnoreCase),
            profile.UpdatedAt,
            profile.IsRuntimePersonalVault,
            CanDelete: true,
            CanShare: false);

    private static WorkspaceProfile ToWorkspaceProfile(UserWorkspaceProfile profile)
        => new(
            profile.WorkspaceId,
            profile.DisplayName,
            profile.UserId,
            profile.AccessMode,
            "vault",
            !string.Equals(profile.AccessMode, "readWrite", StringComparison.OrdinalIgnoreCase),
            profile.UpdatedAt,
            profile.IsRuntimePersonalVault,
            CanDelete: true,
            CanShare: false);

    private static void EnsureWorkspace(UserVaultProfile profile, string workspaceId)
    {
        if (!profile.Enabled)
        {
            throw new WorkspaceAccessException("Workspace is disabled.", StatusCodes.Status404NotFound);
        }
    }

    private static void EnsureWriteAllowed(UserVaultProfile profile, string? relativePath, bool allowPictures = false)
    {
        if (!string.Equals(profile.AccessMode, "readWrite", StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceAccessException("Workspace is read only.", StatusCodes.Status403Forbidden);
        }

        var normalizedRelativePath = NormalizeRelativePath(relativePath);
        if (!allowPictures && IsPicturePath(normalizedRelativePath))
            throw PictureError("Use picture management to change Personal Vault pictures.", 403);
        if (IsDenied(profile, normalizedRelativePath))
        {
            throw new WorkspaceAccessException("Workspace path is denied by profile policy.", StatusCodes.Status403Forbidden);
        }

        var allowedFolders = (profile.AllowedWriteFolders ?? [])
            .Select(NormalizePolicyFolder)
            .Where(folder => !string.IsNullOrEmpty(folder))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (allowedFolders.Length == 0 || string.IsNullOrEmpty(normalizedRelativePath))
        {
            return;
        }

        if (!allowedFolders.Any(folder =>
            string.Equals(normalizedRelativePath, folder, StringComparison.OrdinalIgnoreCase)
            || normalizedRelativePath.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)))
        {
            throw new WorkspaceAccessException("Workspace path is outside the allowed write folders.", StatusCodes.Status403Forbidden);
        }
    }

    private ResolvedWorkspacePath ResolveWorkspacePath(UserVaultProfile profile, string? relativePath, bool requireExisting, IRootedFileSystemSession session)
    {
        var root = ResolveManagedWorkspaceRoot(profile);
        var normalizedRelativePath = NormalizeRelativePath(relativePath);
        if (IsDenied(profile, normalizedRelativePath))
        {
            throw new WorkspaceAccessException("Workspace path is denied by profile policy.", StatusCodes.Status403Forbidden);
        }

        var fullPath = string.IsNullOrEmpty(normalizedRelativePath)
            ? root
            : Path.GetFullPath(Path.Combine(root, normalizedRelativePath));

        if (!IsUnderRoot(root, fullPath))
        {
            throw new WorkspaceAccessException("Workspace path must stay inside the workspace root.", StatusCodes.Status400BadRequest);
        }

        if (requireExisting && !session.TryGetEntry(normalizedRelativePath, out _, allowRoot: true))
        {
            throw new WorkspaceAccessException("Workspace path was not found.", StatusCodes.Status404NotFound);
        }

        return new ResolvedWorkspacePath(fullPath, normalizedRelativePath);
    }

    private static string NormalizeRelativePath(string? relativePath)
    {
        var normalized = (relativePath ?? string.Empty).Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(normalized))
        {
            return string.Empty;
        }

        if (Path.IsPathRooted(normalized) || normalized.Contains(':', StringComparison.Ordinal))
        {
            throw new WorkspaceAccessException("Workspace paths must be relative.", StatusCodes.Status400BadRequest);
        }

        if (normalized is "." or "./")
        {
            return string.Empty;
        }

        normalized = normalized.Trim('/');

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Any(segment => segment is "." or ".."))
        {
            throw new WorkspaceAccessException("Workspace path traversal is not allowed.", StatusCodes.Status400BadRequest);
        }

        return string.Join('/', segments);
    }

    private static bool IsDenied(UserVaultProfile profile, string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }
        if (IsPictureMetadata(relativePath)) return true;
        if (relativePath.Split('/').Any(segment =>
            string.Equals(segment, ProjectOwnerFile, StringComparison.OrdinalIgnoreCase)
            || segment.StartsWith(".openparrot-project-", StringComparison.OrdinalIgnoreCase))) return true;

        var deniedFolders = (profile.DeniedFolders ?? [])
            .Append(".obsidian")
            .Select(NormalizePolicyFolder)
            .Where(folder => !string.IsNullOrEmpty(folder))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return deniedFolders.Any(folder =>
            string.Equals(relativePath, folder, StringComparison.OrdinalIgnoreCase)
            || relativePath.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizePolicyFolder(string? folder)
    {
        try
        {
            return NormalizeRelativePath(folder);
        }
        catch (WorkspaceAccessException)
        {
            return string.Empty;
        }
    }

    private static WorkspaceEntry? ToWorkspaceEntry(UserVaultProfile profile, string workspaceId, RootedEntry entry)
    {
        if (IsDenied(profile, entry.RelativePath))
        {
            return null;
        }

        if (entry.Kind == RootedEntryKind.Directory)
        {
            return new WorkspaceEntry(workspaceId, entry.RelativePath, entry.Name, WorkspaceEntryKind.Directory, null, entry.LastWriteTimeUtc, null, false);
        }

        if (IsHiddenWorkspaceFile(entry.Name))
        {
            return null;
        }

        var extension = Path.GetExtension(entry.Name);
        return new WorkspaceEntry(workspaceId, entry.RelativePath, entry.Name, WorkspaceEntryKind.File, entry.Length, entry.LastWriteTimeUtc, ResolveContentType(extension), IsPreviewable(extension));
    }

    private static string NormalizeMarkdownFileName(string rawName)
    {
        var name = rawName.Trim();
        if (name.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^9];
        }
        else if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^3];
        }

        return $"{NormalizeSlug(name, "note")}.md";
    }

    private static void ValidateJsonText(string text)
    {
        try
        {
            using var _ = System.Text.Json.JsonDocument.Parse(text);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new WorkspaceAccessException($"Workspace JSON is invalid: {ex.Message}", StatusCodes.Status400BadRequest);
        }
    }

    private static string NormalizeFileName(string rawName, string fallbackExtension)
    {
        var name = rawName.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\'))
        {
            throw new WorkspaceAccessException("Workspace entry name is invalid.", StatusCodes.Status400BadRequest);
        }

        var extension = Path.GetExtension(name);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = fallbackExtension;
        }

        var baseName = string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name))
            ? name
            : Path.GetFileNameWithoutExtension(name);

        extension = extension.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(extension) || extension.Contains('/') || extension.Contains('\\'))
        {
            throw new WorkspaceAccessException("File extension is invalid.", StatusCodes.Status400BadRequest);
        }

        return $"{NormalizeSlug(baseName, "file")}{extension}";
    }

    private static string NormalizeFolderName(string rawName)
        => NormalizeSlug(rawName, "folder");

    private static string NormalizeSlug(string rawName, string fallback)
    {
        var name = rawName.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\'))
        {
            throw new WorkspaceAccessException("Workspace entry name is invalid.", StatusCodes.Status400BadRequest);
        }

        var transliterated = new StringBuilder(name.Length);
        foreach (var ch in name.ToLowerInvariant())
        {
            transliterated.Append(ch switch
            {
                'ä' => "ae",
                'ö' => "oe",
                'ü' => "ue",
                'ß' => "ss",
                _ => ch.ToString()
            });
        }

        var normalized = transliterated.ToString().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        var previousWasSeparator = false;

        foreach (var ch in normalized)
        {
            var category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(ch);
                previousWasSeparator = false;
                continue;
            }

            if (!previousWasSeparator)
            {
                builder.Append('-');
                previousWasSeparator = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? fallback : slug;
    }

    private static void UpdateIndexFile(UserVaultProfile profile, IRootedFileSystemSession session, string folderRelativePath, string fileName)
    {
        var indexPath = string.IsNullOrEmpty(folderRelativePath) ? "_index.md" : $"{folderRelativePath}/_index.md";
        var existing = session.TryGetEntry(indexPath, out _) ? session.ReadAllText(indexPath) : string.Empty;
        var fileBaseName = Path.GetFileNameWithoutExtension(fileName);
        if (existing.Contains(fileName, StringComparison.OrdinalIgnoreCase) || existing.Contains($"[[{fileBaseName}]]", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var displayName = CreateDisplayTitle(fileName);
        var line = string.Equals(profile.LinkStyle, "wikilink", StringComparison.OrdinalIgnoreCase)
            ? $"- [[{Path.GetFileNameWithoutExtension(fileName)}]]"
            : $"- [{displayName}]({fileName})";

        var prefix = string.IsNullOrWhiteSpace(existing)
            ? string.Empty
            : existing.EndsWith(Environment.NewLine, StringComparison.Ordinal) ? string.Empty : Environment.NewLine;

        session.AppendAllText(indexPath, $"{prefix}{line}{Environment.NewLine}", encoding: Utf8NoBom);
    }

    private static void RemoveIndexReference(IRootedFileSystemSession session, string folderRelativePath, string fileName)
    {
        var indexPath = string.IsNullOrEmpty(folderRelativePath) ? "_index.md" : $"{folderRelativePath}/_index.md";
        if (!session.TryGetEntry(indexPath, out _))
        {
            return;
        }

        var fileBaseName = Path.GetFileNameWithoutExtension(fileName);
        var lines = session.ReadAllText(indexPath).Split(Environment.NewLine)
            .Where(line => !line.Contains(fileName, StringComparison.OrdinalIgnoreCase)
                && !line.Contains($"[[{fileBaseName}]]", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        session.WriteAllText(indexPath, lines.Length == 0 ? string.Empty : string.Join(Environment.NewLine, lines) + Environment.NewLine, overwrite: true, Utf8NoBom);
    }

    private static string CreateDisplayTitle(string fileName)
        => string.Join(' ', Path.GetFileNameWithoutExtension(fileName)
            .Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    private static bool IsIndexFile(string fileName)
        => string.Equals(fileName, "_index.md", StringComparison.OrdinalIgnoreCase);

    private static bool IsHiddenWorkspaceFile(string fileName)
        => string.Equals(fileName, "_index.md", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "_master_index.md", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, ".DS_Store", StringComparison.OrdinalIgnoreCase);

    private static bool IsMarkdownFileName(string fileName)
        => fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase);

    private static string GetParentRelativePath(string relativePath)
    {
        var index = relativePath.LastIndexOf('/');
        return index < 0 ? string.Empty : relativePath[..index];
    }

    private static bool IsUnderRoot(string root, string fullPath)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var normalizedPath = Path.GetFullPath(fullPath);
        return normalizedPath.StartsWith(normalizedRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || string.Equals(Path.TrimEndingDirectorySeparator(normalizedPath), Path.TrimEndingDirectorySeparator(root), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool IsPreviewable(string extension) => PreviewExtensions.Contains(extension);

    private static string ResolveContentType(string extension)
        => extension.ToLowerInvariant() switch
        {
            ".css" => "text/css",
            ".csv" => "text/csv",
            ".html" => MediaTypeNames.Text.Html,
            ".json" => "application/json",
            ".md" or ".markdown" => "text/markdown",
            ".xml" => MediaTypeNames.Text.Xml,
            ".yaml" or ".yml" => "application/yaml",
            ".txt" or ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" => MediaTypeNames.Text.Plain,
            _ => MediaTypeNames.Application.Octet
        };

    private static string TrimSnippet(string line)
    {
        var snippet = line.Trim();
        return snippet.Length <= 240 ? snippet : snippet[..240];
    }

    private static WorkspaceCreateKind NormalizeCreateKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind) || string.Equals(kind, "markdown", StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceCreateKind.Markdown;
        }

        if (string.Equals(kind, "json", StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceCreateKind.Json;
        }

        if (string.Equals(kind, "text", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "txt", StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceCreateKind.Text;
        }

        throw new WorkspaceAccessException("Workspace file kind is invalid.", StatusCodes.Status400BadRequest);
    }

    private IRootedFileSystemSession OpenWorkspace(UserVaultProfile profile)
    {
        try
        {
            return _fileSystem.OpenRoot(ResolveManagedWorkspaceRoot(profile));
        }
        catch (RootedFileSystemException ex)
        {
            throw ToWorkspaceAccessException(ex);
        }
    }

    internal static WorkspaceAccessException ToWorkspaceAccessException(RootedFileSystemException exception)
        => new(
            exception.Failure switch
            {
                RootedFileSystemFailure.InvalidPath => "Workspace path is invalid.",
                RootedFileSystemFailure.PolicyDenied => "Workspace path is denied by filesystem policy.",
                RootedFileSystemFailure.NotFound => "Workspace path was not found.",
                RootedFileSystemFailure.Conflict => "Workspace entry conflicts with an existing entry.",
                RootedFileSystemFailure.UnsupportedPlatform => "Secure workspace filesystem access is unavailable on this platform.",
                _ => "Workspace filesystem operation failed."
            },
            exception.Failure switch
            {
                RootedFileSystemFailure.InvalidPath => StatusCodes.Status400BadRequest,
                RootedFileSystemFailure.PolicyDenied => StatusCodes.Status403Forbidden,
                RootedFileSystemFailure.NotFound => StatusCodes.Status404NotFound,
                RootedFileSystemFailure.Conflict => StatusCodes.Status409Conflict,
                RootedFileSystemFailure.UnsupportedPlatform => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status500InternalServerError
            });

    private sealed record ResolvedWorkspacePath(string FullPath, string RelativePath);

    private enum WorkspaceCreateKind
    {
        Markdown,
        Json,
        Text
    }
}

public sealed class WorkspaceAccessException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
