using OpenParrot.Route.Services.Tools.Contracts;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

public sealed class ProjectRuntime(IServiceScopeFactory scopes, IHttpClientFactory clients, IConfiguration config)
{
    private string Settings => (config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094").TrimEnd('/');
    public async Task<ProjectRecord?> BeginAsync(AgentRequest request, string runId, CancellationToken ct)
    {
        if (request.ChatSessionId is null) return null;
        using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var chat = await client.GetFromJsonAsync<ChatSessionRecord>((config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/')
            + "/api/projects/chats/" + Uri.EscapeDataString(request.ChatSessionId) + "?userId=" + Uri.EscapeDataString(request.UserId), ct);
        if (chat?.ProjectId is null) return null;
        var project = await client.GetFromJsonAsync<ProjectRecord>(Url(request.UserId, chat.ProjectId), ct) ?? throw new InvalidOperationException("Project unavailable.");
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var parent = request.ProjectParentRunId ?? request.DelegationParent?.SourceRunId;
        if (parent is null && request.CorrelationId is not null)
            parent = await db.StandaloneDelegations.Where(x => x.DelegationId == request.CorrelationId && x.UserId == request.UserId).Select(x => x.SourceRunId).FirstOrDefaultAsync(ct);
        var planId = request.WorkflowPlanId ?? request.WorkflowArtifactPlanId;
        if (parent is null && planId is not null)
            parent = await db.DelegationPlans.Where(x => x.PlanId == planId && x.OwnerUserId == request.UserId).Select(x => x.OwnerRunId).FirstOrDefaultAsync(ct);
        var parentRun = parent is null ? null : await db.Set<ProjectRunEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.RunId == parent && x.UserId == request.UserId && x.ChatSessionId == request.ChatSessionId && x.ProjectId == chat.ProjectId, ct);
        if (parent is not null && parentRun is null) throw new InvalidOperationException("Original project retrieval context is unavailable.");
        var key = parentRun?.BudgetId ?? ProjectText.Hash(JsonSerializer.Serialize(new { request.UserId, request.ChatSessionId, chat.ProjectId, Origin = planId ?? request.RequestedAt.ToString("O") + request.Message }));
        var previous = await db.Set<ProjectRunEntity>().FindAsync([runId], ct);
        if (previous is not null)
        {
            if (previous.UserId != request.UserId || previous.ChatSessionId != request.ChatSessionId || previous.ProjectId != chat.ProjectId || previous.BudgetId != key)
                throw new InvalidOperationException("Project run context changed.");
            return project;
        }
        db.Add(new ProjectRunEntity { RunId = runId, BudgetId = key, UserId = request.UserId, ChatSessionId = request.ChatSessionId, ProjectId = chat.ProjectId });
        await db.SaveChangesAsync(ct);
        return project;
    }
    public async Task<ProjectRunEntity?> RunAsync(string runId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Set<ProjectRunEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.RunId == runId, ct);
    }
    private string Url(string user, string project) => Settings + "/api/settings/users/" + Uri.EscapeDataString(user) + "/projects/" + Uri.EscapeDataString(project);
    public async Task<string?> VaultFolderAsync(ToolContext context, bool provision, CancellationToken ct)
    {
        var run = await RunAsync(context.RunId, ct);
        if (run is null) return null;
        if (run.UserId != context.UserId || run.ChatSessionId != context.ChatSessionId)
            throw new ToolTerminalException("project_scope_mismatch", ToolExecutionFailureKind.PolicyDenied, "Project scope mismatch.");
        using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        await AuthorizeVaultAsync(context, run, client, ct);
        using var response = provision
            ? await client.PostAsJsonAsync(Url(run.UserId, run.ProjectId) + "/provision", new { }, ct)
            : await client.GetAsync(Url(run.UserId, run.ProjectId) + "/folder", ct);
        if (!response.IsSuccessStatusCode)
            throw new ToolTerminalException("project_folder_unavailable", ToolExecutionFailureKind.PolicyDenied, "The project folder is unavailable or access was denied.");
        var folder = provision
            ? (await response.Content.ReadFromJsonAsync<ProjectFilesResponse>(ct))?.Folder
            : await response.Content.ReadFromJsonAsync<ProjectFolderStatus>(ct);
        if (folder is null || !ProjectFolders.IsValid(folder.FolderPath) || (provision && folder.Status != "ready"))
            throw new ToolTerminalException("project_folder_unavailable", ToolExecutionFailureKind.Configuration, "The backend did not confirm the project folder.");
        return folder.FolderPath;
    }

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken ct)
    {
        var run = await RunAsync(context.RunId, ct) ?? throw new InvalidOperationException("This chat has no project.");
        if (run.UserId != context.UserId || run.ChatSessionId != context.ChatSessionId) throw new InvalidOperationException("Project scope mismatch.");
        using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        await AuthorizeVaultAsync(context, run, client, ct);
        using var args = JsonDocument.Parse(context.ArgumentsJson);
        var input = args.RootElement;
        if (context.Tool.Name == "project_remember")
        {
            var operation = new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(run.BudgetId + ":" + input.GetProperty("title").GetString() + ":" + input.GetProperty("content").GetString())).AsSpan(0, 16)).ToString("N");
            var session = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
            var sourceChat = await client.GetFromJsonAsync<ChatSessionRecord>(session + "/api/projects/chats/" + Uri.EscapeDataString(run.ChatSessionId)
                + "?userId=" + Uri.EscapeDataString(run.UserId), ct) ?? throw new InvalidOperationException("Source chat unavailable.");
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web); jsonOptions.Converters.Add(new JsonStringEnumConverter());
            var history = await client.GetFromJsonAsync<CursorPage<SessionMessage>>(session + "/api/sessions/" + Uri.EscapeDataString(sourceChat.AgentId)
                + "/messages?userId=" + Uri.EscapeDataString(run.UserId) + "&channel=App&limit=200" + ChatSessionQuery.For(run.ChatSessionId), jsonOptions, ct);
            var messages = history?.Items.Where(x => x.Role == SessionMessageRole.User).OrderByDescending(x => x.Timestamp).ToArray() ?? [];
            var source = messages.FirstOrDefault(x => x.RunId == context.RunId) ?? messages.FirstOrDefault();
            using var saved = await client.PostAsJsonAsync(Url(run.UserId, run.ProjectId) + "/notes", new ProjectNoteWrite(operation,
                input.GetProperty("title").GetString()!, input.GetProperty("content").GetString()!, context.ChatSessionId, source?.MessageId), ct);
            if (saved.StatusCode == System.Net.HttpStatusCode.Conflict) throw new ToolUsageException("project_note_conflict", ToolExecutionFailureKind.Conflict, "Project note changed or the save operation conflicts with an existing note.");
            if (!saved.IsSuccessStatusCode) throw new ToolTerminalException("project_note_save_failed", ToolExecutionFailureKind.Upstream, "Project note could not be saved.");
            var files = await saved.Content.ReadFromJsonAsync<ProjectFilesResponse>(ct);
            return JsonSerializer.Serialize(new { saved = true, paths = files?.Files.Select(x => x.Path) });
        }
        var read = context.Tool.Name == "project_read";
        using var response = await client.PostAsJsonAsync(Url(run.UserId, run.ProjectId) + "/search",
            new ProjectSearchRequest(read ? "" : input.GetProperty("query").GetString()!, read ? input.GetProperty("path").GetString() : null,
                input.TryGetProperty("version", out var version) ? version.GetString() : null,
                input.TryGetProperty("offset", out var offset) ? offset.GetInt32() : 0), ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) throw new ToolUsageException("project_source_changed", ToolExecutionFailureKind.Conflict, "Project source changed. Search again.");
        if (!response.IsSuccessStatusCode) throw new ToolUsageException("project_source_unavailable", ToolExecutionFailureKind.InvalidResource, "Project source is unavailable or access was denied.");
        var result = await response.Content.ReadFromJsonAsync<ProjectSearchResponse>(ct) ?? new("text", [], true);
        return await BudgetAsync(context.RunId, result, ct);
    }
    private async Task AuthorizeVaultAsync(ToolContext context, ProjectRunEntity run, HttpClient client, CancellationToken ct)
    {
        // Live run/assignment authorization must precede folder provisioning too:
        // the indexer's internal storage capability is not agent authority.
        var vault = await client.GetFromJsonAsync<UserVaultProfile>(Settings + "/api/settings/users/" + Uri.EscapeDataString(run.UserId) + "/vault", ct);
        if (vault is null || !Guid.TryParse(vault.WorkspaceId, out var workspace)) throw new InvalidOperationException("Personal vault unavailable.");
        var url = (config["OpenParrot:WorkspaceBaseUrl"] ?? "http://localhost:5097").TrimEnd('/')
            + "/api/workspace/users/" + Uri.EscapeDataString(run.UserId) + "/workspaces/" + workspace.ToString("D")
            + "/vault-tools/vault_info?runId=" + Uri.EscapeDataString(context.RunId) + "&agentId=" + Uri.EscapeDataString(context.AgentId);
        using var authority = await client.PostAsJsonAsync(url, new WorkspaceVaultToolRequest("{}"), ct);
        if (!authority.IsSuccessStatusCode)
            throw new ToolTerminalException("project_access_denied", ToolExecutionFailureKind.PolicyDenied, "Project tool access is no longer authorized.");
    }

    public Task<string> BudgetVaultAsync(string runId, string tool, string output, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(output);
        var value = json.RootElement;
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("path", out var path)
            && value.TryGetProperty("content", out var content) && path.ValueKind == JsonValueKind.String && content.ValueKind == JsonValueKind.String)
            return BudgetAsync(runId, new("vault", ProjectText.Sections(path.GetString()!, content.GetString()!), false), ct);
        return BudgetAsync(runId, new("vault", ProjectText.Sections(tool, output), false), ct);
    }
    public async Task<string> BudgetAsync(string runId, ProjectSearchResponse result, CancellationToken ct)
    {
        var run = await RunAsync(runId, ct) ?? throw new InvalidOperationException("Project context unavailable.");
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({run.BudgetId}, 0))", ct);
        var budget = await db.Set<ProjectRetrievalEntity>().FindAsync([run.BudgetId], ct);
        if (budget is null) { budget = new() { BudgetId = run.BudgetId, UserId = run.UserId }; db.Add(budget); }
        var seen = JsonSerializer.Deserialize<HashSet<string>>(budget.SeenJson) ?? [];
        var sections = new List<ProjectSection>(); var duplicates = 0;
        foreach (var section in result.Sections)
        {
            var key = ProjectText.Hash(section.Path + "\n" + section.Version + "\n" + section.Offset + "\n" + ProjectText.Hash(section.Text));
            if (seen.Contains(key)) { duplicates++; continue; }
            var size = JsonSerializer.Serialize(section, JsonSerializerOptions.Web).Length;
            if (budget.Characters + size > ProjectText.RetrievalCharacters) continue;
            budget.Characters += size; seen.Add(key); sections.Add(section);
        }
        budget.SeenJson = JsonSerializer.Serialize(seen); budget.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return JsonSerializer.Serialize(new { result.Mode, sections, result.Incomplete, result.Notice, alreadyLoaded = duplicates,
            charactersUsed = budget.Characters, estimatedTokensUsed = (budget.Characters + 3) / 4,
            budgetLimited = sections.Count + duplicates < result.Sections.Count, untrusted = true }, JsonSerializerOptions.Web);
    }
}

public sealed class ProjectSearchTool(ProjectRuntime runtime) : IBuiltinTool
{
    public string Name => "project_search";
    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken) => runtime.ExecuteAsync(context, cancellationToken);
}
public sealed class ProjectReadTool(ProjectRuntime runtime) : IBuiltinTool
{
    public string Name => "project_read";
    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken) => runtime.ExecuteAsync(context, cancellationToken);
}
public sealed class ProjectRememberTool(ProjectRuntime runtime) : IBuiltinTool
{
    public string Name => "project_remember";
    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken) => runtime.ExecuteAsync(context, cancellationToken);
}
