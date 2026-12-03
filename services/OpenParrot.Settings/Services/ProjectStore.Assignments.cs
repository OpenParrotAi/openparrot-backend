using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Settings.Services;

public sealed partial class ProjectStore
{
    public async Task<ProjectSourceAssignment> AssignSourceAsync(string user, string id, ProjectSourceAssign body, CancellationToken ct)
    {
        string path;
        try { path = ProjectText.Path(body.Path); }
        catch (ArgumentException) { throw new BadHttpRequestException("Invalid document path."); }
        if (!Guid.TryParseExact(body.OperationId, "N", out _)) throw new BadHttpRequestException("Invalid assignment operation.");
        var project = await PrepareFolderAsync(user, id, true, ct);
        // Persist the original memberships before touching storage. A retry after a
        // lost Workspace response must not infer membership from the moved path.
        await using (var begin = await db.Database.BeginTransactionAsync(ct))
        {
            await SettingsUserLifecycleFence.AcquireAsync(db, SettingsUserLifecycleFence.HashUserId(user), ct);
            await EnsureAssignmentUserAsync(user, ct);
            var previous = await db.Set<ProjectAssignmentEntity>().FindAsync([user, body.OperationId], ct);
            if (previous is null)
            {
                var initialMembers = await MembershipAsync(user, path, ct);
                var ids = initialMembers.Select(x => x.ProjectId).Append(id).Distinct().ToArray();
                foreach (var member in ids)
                {
                    if (member != id && !await db.Set<ProjectSourceEntity>().AnyAsync(x => x.ProjectId == member && x.Path == path, ct)
                        && await db.Set<ProjectSourceEntity>().CountAsync(x => x.ProjectId == member, ct) >= 500)
                        throw new BadHttpRequestException("Project source limit reached.");
                }
                db.Add(new ProjectAssignmentEntity { UserId = user, OperationId = body.OperationId, ProjectId = id,
                    SourcePath = path, MembershipsJson = JsonSerializer.Serialize(ids) });
                await db.SaveChangesAsync(ct);
            }
            else if (previous.ProjectId != id || previous.SourcePath != path)
                throw new BadHttpRequestException("Assignment operation was reused.", 409);
            await begin.CommitAsync(ct);
        }

        await using var finish = await db.Database.BeginTransactionAsync(ct);
        await SettingsUserLifecycleFence.AcquireAsync(db, SettingsUserLifecycleFence.HashUserId(user), ct);
        await EnsureAssignmentUserAsync(user, ct);
        var operation = await db.Set<ProjectAssignmentEntity>().SingleAsync(x => x.UserId == user && x.OperationId == body.OperationId, ct);
        await db.Entry(operation).ReloadAsync(ct);
        if (operation.DestinationPath is { } completed) return new(path, completed);
        var membersToPreserve = JsonSerializer.Deserialize<string[]>(operation.MembershipsJson)!;
        var rows = await db.Set<ProjectSourceEntity>().Where(x => x.Path == path
            && db.Set<ProjectEntity>().Any(p => p.ProjectId == x.ProjectId && p.UserId == user)).ToListAsync(ct);
        var members = membersToPreserve.Concat(rows.Select(x => x.ProjectId)).Distinct().ToArray();
        foreach (var member in members.Where(member => member != id && rows.All(row => row.ProjectId != member)))
            if (await db.Set<ProjectSourceEntity>().CountAsync(x => x.ProjectId == member, ct) >= 500)
                throw new BadHttpRequestException("Project source limit reached.");
        // Serialize assignments for this user across both storage and metadata.
        // Workspace keeps its own receipt so rolling back this transaction is safe.
        project = await OwnedAsync(user, id, ct);
        using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var root = (config["OpenParrot:WorkspaceBaseUrl"] ?? "http://localhost:5097").TrimEnd('/');
        var request = new ProjectFileRequest(Record(project).FolderPath, [], UserOperation: true,
            ProjectId: id, Assignment: body with { Path = path });
        using var response = await client.PostAsJsonAsync(root + "/api/internal/project-files/" + Uri.EscapeDataString(user), request, ct);
        if (!response.IsSuccessStatusCode)
            throw new BadHttpRequestException("The document could not be moved to the project folder.", (int)response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<ProjectFilesResponse>(ct))?.Assignment;
        if (result is null || result.PreviousPath != path || !ProjectText.Belongs(ProjectText.Path(result.Path), Record(project).FolderPath, []))
            throw new BadHttpRequestException("The backend did not confirm the document destination.", 503);
        if (result.Path != path) db.RemoveRange(rows);
        foreach (var member in await db.Set<ProjectEntity>().Where(x => x.UserId == user && members.Contains(x.ProjectId)).ToListAsync(ct))
        {
            if (member.ProjectId != id && !await db.Set<ProjectSourceEntity>().AnyAsync(x => x.ProjectId == member.ProjectId && x.Path == result.Path, ct))
                db.Add(new ProjectSourceEntity { ProjectId = member.ProjectId, Path = result.Path });
            member.NextIndexAt = DateTimeOffset.UtcNow; member.IndexState = "pending";
            member.Revision++; member.UpdatedAt = DateTimeOffset.UtcNow;
        }
        operation.DestinationPath = result.Path;
        await db.SaveChangesAsync(ct);
        await finish.CommitAsync(ct);
        return result;
    }

    private async Task EnsureAssignmentUserAsync(string user, CancellationToken ct)
    {
        if (await db.UserErasureTombstones.AnyAsync(x => x.UserIdHash == SettingsUserLifecycleFence.HashUserId(user), ct))
            throw new BadHttpRequestException("User unavailable.", 404);
    }
}
