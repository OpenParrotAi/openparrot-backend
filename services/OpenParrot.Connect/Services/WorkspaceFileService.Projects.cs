using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Filesystem;
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenParrot.Connect.Services;

public sealed partial class WorkspaceFileService
{
    private string ResolveProjectWritePath(UserVaultProfile profile, IRootedFileSystemSession session,
        string folder, string path, bool overwrite)
    {
        if (!ProjectFolders.IsValid(folder)) throw new WorkspaceAccessException("Invalid project folder.", 400);
        try { path = ProjectText.Path(path); }
        catch (ArgumentException) { throw new WorkspaceAccessException("Invalid project document path.", 400); }
        ResolveWorkspacePath(profile, folder, true, session);
        // Existence and the subsequent write share the caller's mutation lock.
        // Never redirect an explicit replacement of an existing document.
        if (overwrite)
        {
            var original = ResolveWorkspacePath(profile, path, false, session);
            if (session.TryGetEntry(original.RelativePath, out _)) return path;
        }
        if (path.StartsWith(folder + "/", StringComparison.Ordinal)) return path;
        if (path.StartsWith("projects/", StringComparison.OrdinalIgnoreCase))
            throw new WorkspaceAccessException("New documents must belong to the current project folder.", 400);
        return folder + "/" + path;
    }

    private void EnsureProjectWriteParents(UserVaultProfile profile, IRootedFileSystemSession session, string folder, string path)
    {
        if (!path.StartsWith(folder + "/", StringComparison.Ordinal)) return;
        var parent = GetParentRelativePath(path);
        // Check every intermediate folder before creating any of them.
        for (var index = folder.Length; index < parent.Length; index++)
            if (parent[index] == '/') EnsureWriteAllowed(profile, parent[..index]);
        EnsureWriteAllowed(profile, parent);
        ResolveWorkspacePath(profile, parent, false, session);
        session.CreateDirectory(parent);
    }

    private sealed record ProjectMoveReceipt(string Source, string Destination, string Hash, bool Completed = false);

    public ProjectSourceAssignment AssignProjectFile(UserVaultProfile profile, string folder, ProjectSourceAssign request)
    {
        try { return AssignProjectFileCore(profile, folder, request); }
        catch (RootedFileSystemException ex) { throw ToWorkspaceAccessException(ex); }
    }

    private ProjectSourceAssignment AssignProjectFileCore(UserVaultProfile profile, string folder, ProjectSourceAssign request)
    {
        if (!ProjectFolders.IsValid(folder) || !Guid.TryParseExact(request.OperationId, "N", out _))
            throw new WorkspaceAccessException("Invalid document assignment.", 400);
        string source;
        try { source = ProjectText.Path(request.Path); }
        catch (ArgumentException) { throw new WorkspaceAccessException("Invalid document path.", 400); }
        using var mutationLock = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        EnsureWorkspace(profile, profile.WorkspaceId);
        EnsureWriteAllowed(profile, source);
        EnsureWriteAllowed(profile, folder);
        using var session = OpenWorkspace(profile);
        ResolveWorkspacePath(profile, folder, true, session);
        ResolveWorkspacePath(profile, source, false, session);
        var receipts = folder + "/.openparrot-project-moves";
        var receiptPath = receipts + "/" + request.OperationId + ".json";
        ProjectMoveReceipt receipt;
        if (session.TryGetEntry(receiptPath, out var receiptEntry))
        {
            if (receiptEntry!.Kind != RootedEntryKind.File || receiptEntry.Length > 8192)
                throw new WorkspaceAccessException("Invalid document assignment receipt.", 409);
            try { receipt = JsonSerializer.Deserialize<ProjectMoveReceipt>(session.ReadAllText(receiptPath))!; }
            catch (JsonException) { throw new WorkspaceAccessException("Invalid document assignment receipt.", 409); }
            if (receipt is null || receipt.Source != source || receipt.Hash is null || receipt.Hash.Length != 64)
                throw new WorkspaceAccessException("Assignment operation was reused.", 409);
            try
            {
                if (!ProjectText.Belongs(ProjectText.Path(receipt.Destination), folder, []))
                    throw new WorkspaceAccessException("Invalid document assignment receipt.", 409);
            }
            catch (ArgumentException) { throw new WorkspaceAccessException("Invalid document assignment receipt.", 409); }
        }
        else
        {
            if (session.GetEntry(source).Kind != RootedEntryKind.File)
                throw new WorkspaceAccessException("Only files can be assigned to projects.", 400);
            var destination = source;
            if (!source.StartsWith(folder + "/", StringComparison.Ordinal))
            {
                var name = Path.GetFileName(source);
                destination = folder + "/" + name;
                for (var suffix = 2; session.TryGetEntry(destination, out _); suffix++)
                {
                    if (suffix > 10000) throw new WorkspaceAccessException("No available document name.", 409);
                    destination = folder + "/" + Path.GetFileNameWithoutExtension(name) + "-" + suffix + Path.GetExtension(name);
                }
            }
            EnsureWriteAllowed(profile, destination);
            ResolveWorkspacePath(profile, destination, false, session);
            using var stream = session.OpenRead(source);
            receipt = new(source, destination, Convert.ToHexString(SHA256.HashData(stream)));
            var json = JsonSerializer.Serialize(receipt);
            EnsureWriteCapacity(profile, Utf8NoBom.GetByteCount(json));
            session.CreateDirectory(receipts);
            session.WriteAllText(receiptPath, json, false, Utf8NoBom);
        }
        EnsureWriteAllowed(profile, receipt.Destination);
        ResolveWorkspacePath(profile, receipt.Destination, false, session);
        if (!receipt.Completed && source != receipt.Destination)
        {
            if (session.TryGetEntry(source, out _))
            {
                using (var stream = session.OpenRead(source))
                    if (Convert.ToHexString(SHA256.HashData(stream)) != receipt.Hash)
                        throw new WorkspaceAccessException("Document changed during assignment.", 409);
                session.Move(source, receipt.Destination);
            }
            else
            {
                using var stream = session.OpenRead(receipt.Destination);
                if (Convert.ToHexString(SHA256.HashData(stream)) != receipt.Hash)
                    throw new WorkspaceAccessException("Document changed during assignment.", 409);
            }
            if (IsMarkdownFileName(source))
            {
                RemoveIndexReference(session, GetParentRelativePath(source), Path.GetFileName(source));
                UpdateIndexFile(profile, session, GetParentRelativePath(receipt.Destination), Path.GetFileName(receipt.Destination));
            }
        }
        if (session.GetEntry(receipt.Destination).Kind != RootedEntryKind.File)
            throw new WorkspaceAccessException("Document destination unavailable.", 409);
        if (!receipt.Completed)
            session.WriteAllText(receiptPath, JsonSerializer.Serialize(receipt with { Completed = true }), true, Utf8NoBom);
        return new(source, receipt.Destination);
    }

    private const string ProjectOwnerFile = ".openparrot-project";

    public (ProjectFolderStatus Folder, bool Occupied) ProjectFolder(
        UserVaultProfile profile, string path, string? projectId, bool requireOwnership, bool provision = false)
    {
        try { return ProjectFolderCore(profile, path, projectId, requireOwnership, provision); }
        catch (RootedFileSystemException ex) { throw ToWorkspaceAccessException(ex); }
    }

    private (ProjectFolderStatus Folder, bool Occupied) ProjectFolderCore(
        UserVaultProfile profile, string path, string? projectId, bool requireOwnership, bool provision)
    {
        if (!ProjectFolders.IsValid(path) || (projectId is not null && !Guid.TryParseExact(projectId, "N", out _))
            || (provision && projectId is null))
            throw new WorkspaceAccessException("Invalid project folder.", StatusCodes.Status400BadRequest);
        using var mutationLock = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        EnsureWorkspace(profile, profile.WorkspaceId);
        if (provision) EnsureWriteAllowed(profile, path);
        using var session = OpenWorkspace(profile);
        var target = ResolveWorkspacePath(profile, path, requireExisting: false, session).RelativePath;
        if (session.TryGetEntry(target, out var existing))
        {
            var occupied = existing!.Kind != RootedEntryKind.Directory;
            if (!occupied && requireOwnership)
                occupied = !HasProjectOwner(session, target + "/" + ProjectOwnerFile, projectId);
            return (new(path, occupied ? "missing" : "ready"), occupied);
        }
        if (!provision) return (new(path, "missing"), false);

        var parent = path[..path.IndexOf('/')];
        // Validate every published write path before creating even the parent.
        EnsureWriteAllowed(profile, parent);
        EnsureWriteAllowed(profile, path);
        ResolveWorkspacePath(profile, parent, requireExisting: false, session);
        session.CreateDirectory(parent);
        var staging = parent + "/.openparrot-project-" + projectId;
        if (!session.TryGetEntry(staging, out _)) session.CreateDirectory(staging, recursive: false);
        var ownerPath = staging + "/" + ProjectOwnerFile;
        if (!session.TryGetEntry(ownerPath, out _))
        {
            if (session.Enumerate(staging).Count != 0)
                throw new WorkspaceAccessException("Project folder reservation conflicts with existing storage.", StatusCodes.Status409Conflict);
            EnsureWriteCapacity(profile, 32);
            session.WriteAllText(ownerPath, projectId!, overwrite: false, Utf8NoBom);
        }
        if (!HasProjectOwner(session, ownerPath, projectId))
            throw new WorkspaceAccessException("Project folder reservation conflicts with existing storage.", StatusCodes.Status409Conflict);
        try
        {
            // The ownership receipt moves with the folder, so a lost response can
            // be retried without adopting another folder or creating a second one.
            session.Move(staging, target);
        }
        catch (RootedFileSystemException ex) when (ex.Failure == RootedFileSystemFailure.Conflict)
        {
            return (new(path, "missing"), true);
        }
        return (new(path, "ready"), false);
    }

    private static bool HasProjectOwner(IRootedFileSystemSession session, string path, string? projectId)
    {
        if (!session.TryGetEntry(path, out var entry) || entry!.Kind != RootedEntryKind.File || entry.Length != 32) return false;
        using var stream = session.OpenRead(path);
        using var reader = new StreamReader(stream, Utf8NoBom);
        var buffer = new char[33];
        return reader.ReadBlock(buffer, 0, buffer.Length) == 32 && new string(buffer, 0, 32) == projectId;
    }
}
