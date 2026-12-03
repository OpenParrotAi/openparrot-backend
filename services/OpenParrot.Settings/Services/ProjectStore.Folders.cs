using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Settings.Services;

public sealed partial class ProjectStore
{
    private static bool Belongs(ProjectEntity project, string path, IEnumerable<string> links) =>
        ProjectText.Belongs(path, Record(project).FolderPath, links)
        || (project.FolderPath is null && ProjectText.Belongs(path, "projects/" + project.ProjectId, links));

    private async Task<string> AvailableFolderPathAsync(string user, string name, IEnumerable<string>? occupiedPaths, CancellationToken ct)
    {
        var paths = await db.Set<ProjectEntity>().Where(p => p.UserId == user && p.FolderPath != null)
            .Select(p => p.FolderPath!).ToListAsync(ct);
        var reserved = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (occupiedPaths is not null) reserved.UnionWith(occupiedPaths);
        for (var number = 1; number <= 10000; number++)
        {
            var path = "projects/" + ProjectFolders.Name(name, number);
            if (!reserved.Contains(path)) return path;
        }
        throw new BadHttpRequestException("No available project folder name.", 409);
    }

    private async Task<ProjectFilesResponse> FolderRequestAsync(ProjectEntity project, bool userOperation, bool provision, CancellationToken ct)
    {
        var request = new ProjectFileRequest(Record(project).FolderPath, [], Provision: provision, UserOperation: userOperation,
            ProjectId: project.ProjectId, FolderOnly: !provision, ResolveLegacyFolder: project.FolderPath is null,
            RequireOwnership: project.FolderPath is not null && !project.FolderProvisioned);
        using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var root = (config["OpenParrot:WorkspaceBaseUrl"] ?? "http://localhost:5097").TrimEnd('/');
        using var response = await client.PostAsJsonAsync(root + "/api/internal/project-files/" + Uri.EscapeDataString(project.UserId), request, ct);
        if (!response.IsSuccessStatusCode)
            throw new BadHttpRequestException((int)response.StatusCode == 409
                ? "The project folder conflicts with existing storage. Resolve the conflict before preparing the folder."
                : "The Personal Vault folder is unavailable or access was denied.", (int)response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<ProjectFilesResponse>(ct);
        if (result?.Folder is null || !ProjectFolders.IsValid(result.Folder.FolderPath)
            || (project.FolderPath is not null && result.Folder.FolderPath != project.FolderPath)
            || (project.FolderPath is null && result.Folder.FolderPath != "Projects/" + project.ProjectId && result.Folder.FolderPath != "projects/" + project.ProjectId)
            || result.Folder.Status is not ("ready" or "missing"))
            throw new BadHttpRequestException("The backend does not support project folder status. Update the backend before preparing folders.", 503);
        return result;
    }

    public async Task<ProjectFolderStatus> FolderStatusAsync(string user, string id, bool userOperation, CancellationToken ct)
    {
        var project = await OwnedAsync(user, id, ct);
        try { return (await FolderRequestAsync(project, userOperation, false, ct)).Folder!; }
        catch (BadHttpRequestException ex) when (ex.StatusCode is 403 or 404 or >= 500)
        { return new(Record(project).FolderPath, "unavailable"); }
        catch (HttpRequestException) { return new(Record(project).FolderPath, "unavailable"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(Record(project).FolderPath, "unavailable"); }
    }

    private async Task<ProjectEntity> PrepareFolderAsync(string user, string id, bool userOperation, CancellationToken ct)
    {
        var occupiedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var attempt = 0; attempt < 10000; attempt++)
        {
            ProjectEntity project;
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                var hash = SettingsUserLifecycleFence.HashUserId(user);
                await SettingsUserLifecycleFence.AcquireAsync(db, hash, ct);
                if (await db.UserErasureTombstones.AnyAsync(x => x.UserIdHash == hash, ct))
                    throw new BadHttpRequestException("User unavailable.", 404);
                project = await OwnedAsync(user, id, ct);
                await db.Entry(project).ReloadAsync(ct);
                if (db.Entry(project).State == EntityState.Detached) throw new BadHttpRequestException("Project not found.", 404);
                if (!project.FolderProvisioned)
                {
                    var status = await FolderRequestAsync(project, userOperation, false, ct);
                    if (project.FolderPath is null || status.FolderOccupied)
                    {
                        if (status.FolderOccupied) occupiedPaths.Add(status.Folder!.FolderPath);
                        project.FolderPath = status.Folder!.Status == "ready" && !status.FolderOccupied
                            ? status.Folder.FolderPath
                            : await AvailableFolderPathAsync(user, project.Name, occupiedPaths, ct);
                        project.FolderProvisioned = status.Folder.Status == "ready" && !status.FolderOccupied;
                        project.Revision++;
                        project.NextIndexAt = DateTimeOffset.UtcNow;
                    }
                    await db.SaveChangesAsync(ct);
                }
                // Commit the reservation before publishing the directory. The
                // durable ownership receipt reconciles retries after lost replies.
                await tx.CommitAsync(ct);
            }
            var prepared = await FolderRequestAsync(project, userOperation, true, ct);
            if (prepared.FolderOccupied)
            {
                if (project.FolderProvisioned) throw new BadHttpRequestException("The project folder path is occupied by a file.", 409);
                continue;
            }
            await using var finish = await db.Database.BeginTransactionAsync(ct);
            await SettingsUserLifecycleFence.AcquireAsync(db, SettingsUserLifecycleFence.HashUserId(user), ct);
            await db.Entry(project).ReloadAsync(ct);
            if (db.Entry(project).State == EntityState.Detached || await db.UserErasureTombstones.AnyAsync(x => x.UserIdHash == SettingsUserLifecycleFence.HashUserId(user), ct))
                throw new BadHttpRequestException("User unavailable.", 404);
            if (project.FolderPath != prepared.Folder!.FolderPath) continue;
            project.FolderProvisioned = true;
            await db.SaveChangesAsync(ct);
            await finish.CommitAsync(ct);
            return project;
        }
        throw new BadHttpRequestException("No available project folder name.", 409);
    }
}
