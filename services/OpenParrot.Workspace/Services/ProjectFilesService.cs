using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Workspace.Services;

internal sealed class ProjectFilesService(WorkspaceFileService files, WorkspaceMetadataClient metadata, IHttpClientFactory clients, IConfiguration config)
{
    public async Task<ProjectFilesResponse> ExecuteAsync(string user, ProjectFileRequest request, CancellationToken ct)
    {
        var folder = ProjectText.Path(request.FolderPath);
        if (!ProjectFolders.IsValid(folder) || request.Paths.Count > 500
            || (request.ResolveLegacyFolder && !ProjectFolders.IsLegacy(folder, request.ProjectId)))
            throw new BadHttpRequestException("Invalid project folder.");
        using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var root = (config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094").TrimEnd('/');
        var vault = await client.GetFromJsonAsync<UserVaultProfile>(root + "/api/settings/users/" + Uri.EscapeDataString(user) + "/vault", ct);
        if (vault is null || !Guid.TryParse(vault.WorkspaceId, out var wid)) throw new BadHttpRequestException("Vault unavailable.", 404);
        var profile = await metadata.GetAsync(user, wid, ct) ?? throw new BadHttpRequestException("Vault unavailable.", 404);
        var mode = request.UserOperation ? profile.AccessMode : PersonalVaultAccess.EffectiveAgentMode(profile);
        if (mode == "none") throw new BadHttpRequestException("Vault access is disabled.", 403);
        profile = profile with { AccessMode = mode };
        if (request.Assignment is not null && !request.UserOperation)
            throw new BadHttpRequestException("Document assignment requires user access.", 403);
        if (request.ResolveLegacyFolder)
        {
            var original = files.ProjectFolder(profile, "Projects/" + request.ProjectId, request.ProjectId, false);
            var normalized = files.ProjectFolder(profile, "projects/" + request.ProjectId, request.ProjectId, false);
            if (original.Folder.Status == "ready" && normalized.Folder.Status == "ready")
            {
                var parents = files.ListDirectory(profile, profile.WorkspaceId, "").Entries
                    .Where(e => e.Kind == WorkspaceEntryKind.Directory && e.Name is "Projects" or "projects").ToArray();
                if (parents.Length != 1)
                    throw new BadHttpRequestException("Both legacy project folders exist. Resolve the folder conflict before preparing the project.", 409);
                // Case-insensitive volumes resolve both spellings to one directory.
                folder = parents[0].Name + "/" + request.ProjectId;
            }
            else folder = normalized.Folder.Status == "ready" ? normalized.Folder.FolderPath : original.Folder.FolderPath;
            if (original.Occupied || normalized.Occupied)
                throw new BadHttpRequestException("A legacy project folder path is occupied by a file.", 409);
        }
        var folderResult = files.ProjectFolder(profile, folder, request.ProjectId, request.RequireOwnership, request.Provision || request.Note is not null);
        if (request.Assignment is { } assignment)
        {
            if (folderResult.Folder.Status != "ready" || folderResult.Occupied)
                throw new BadHttpRequestException("Project folder unavailable.", 409);
            return new([], Assignment: files.AssignProjectFile(profile, folder, assignment));
        }
        if (request.Note is not null && folderResult.Occupied)
            throw new BadHttpRequestException("The project folder path is occupied by a file or another folder.", 409);
        if (request.FolderOnly || request.Provision)
            return new([], Folder: folderResult.Folder, FolderOccupied: folderResult.Occupied);
        if (request.Note is { } note)
        {
            if (!Guid.TryParse(note.OperationId, out var operation) || string.IsNullOrWhiteSpace(note.Title) || note.Title.Length > 120 || note.Content is null || note.Content.Length > 100000 || note.ChatSessionId?.Length > 128 || note.MessageId?.Length > 128)
                throw new BadHttpRequestException("Invalid project note.");
            var path = note.Path is null ? folder + "/" + operation.ToString("N") + ".md" : ProjectText.Path(note.Path);
            if (!path.StartsWith(folder + "/", StringComparison.Ordinal) || !path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) throw new BadHttpRequestException("Note must belong to the project folder.");
            var text = "# " + note.Title.Replace('\n', ' ').Replace('\r', ' ') + "\n\n" + note.Content;
            if (note.ChatSessionId is not null)
                text += "\n\nSource: chat " + Uri.EscapeDataString(note.ChatSessionId) + (note.MessageId is null ? "" : ", message " + Uri.EscapeDataString(note.MessageId)) + "\n";
            WorkspaceFilePreview? before = null;
            try { before = files.PreviewFile(profile, profile.WorkspaceId, path); } catch (WorkspaceAccessException ex) when (ex.StatusCode == 404) { }
            if (before is not null)
            {
                if (before.Text == text) return new([Read(profile, path)]);
                if (note.Path is null || note.ExpectedVersion is null || ProjectText.Hash(before.Text ?? "") != note.ExpectedVersion)
                    throw new BadHttpRequestException("Note changed or operation ID was reused.", 409);
                files.SaveFile(profile, profile.WorkspaceId, new(path, text, note.ExpectedVersion));
            }
            else
            {
                if (note.Path is not null) throw new BadHttpRequestException("Note no longer exists.", 409);
                files.CreateMarkdownFile(profile, profile.WorkspaceId, new(folder, operation.ToString("N") + ".md", text));
            }
            return new([Read(profile, path)]);
        }
        if (request.Provision) return new([]);
        if (request.ReadPath is not null)
        {
            var path = ProjectText.Path(request.ReadPath);
            if (!ProjectText.Belongs(path, folder, request.Paths)) throw new BadHttpRequestException("Source unavailable.", 404);
            if (folderResult.Folder.Status != "ready" && path.StartsWith(folder + "/", StringComparison.Ordinal) && !request.Paths.Contains(path, StringComparer.Ordinal))
                throw new BadHttpRequestException("Source unavailable.", 404);
            return new([Read(profile, path)]);
        }
        var paths = request.Paths.Select(ProjectText.Path).ToHashSet(StringComparer.Ordinal);
        var folders = new Queue<string>();
        if (folderResult.Folder.Status == "ready") folders.Enqueue(folder);
        var incomplete = false;
        while (folders.TryDequeue(out var parent))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in files.ListDirectory(profile, profile.WorkspaceId, parent).Entries)
                    if (entry.Kind == WorkspaceEntryKind.Directory) folders.Enqueue(entry.Path); else paths.Add(entry.Path);
            }
            catch (WorkspaceAccessException ex) when (ex.StatusCode is 403 or 404) { incomplete |= ex.StatusCode == 403; }
        }
        var results = new List<ProjectFile>(); var chars = 0;
        foreach (var path in paths.Order(StringComparer.Ordinal).Where(path => request.AfterPath is null || StringComparer.Ordinal.Compare(path, request.AfterPath) > 0))
        {
            ct.ThrowIfCancellationRequested();
            if (results.Count >= 1000) return new(results, incomplete, results[^1].Path);
            try
            {
                var file = Read(profile, path);
                if (results.Count > 0 && chars + (file.Text?.Length ?? 0) > 2_000_000) return new(results, incomplete, results[^1].Path);
                chars += file.Text?.Length ?? 0;
                results.Add(file);
            }
            catch (WorkspaceAccessException ex) when (ex.StatusCode is 400 or 403 or 404) { results.Add(new(path, "", null, "unavailable")); }
        }
        return new(results, incomplete);
    }
    private ProjectFile Read(UserVaultProfile profile, string path)
    {
        var preview = files.PreviewFile(profile, profile.WorkspaceId, path);
        if (preview.Text is null || preview.Truncated) return new(path, "", null, "unsupported");
        var text = preview.Text;
        return new(path, ProjectText.Hash(text), text, "available");
    }
}
