using OpenParrot.Shared.Llm;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Settings.Services;

public sealed partial class ProjectStore(SettingsDbContext db, IHttpClientFactory clients, IConfiguration config)
{
    public static ProjectRecord Record(ProjectEntity p) => new(p.ProjectId, p.Name, p.Goal, p.Instructions, p.Archived, p.FolderPath ?? "Projects/" + p.ProjectId, p.UpdatedAt, p.Revision);
    public async Task<ProjectEntity> OwnedAsync(string user, string id, CancellationToken ct) =>
        await db.Set<ProjectEntity>().SingleOrDefaultAsync(p => p.UserId == user && p.ProjectId == id, ct)
        ?? throw new BadHttpRequestException("Project not found.", 404);
    public async Task<IReadOnlyList<ProjectRecord>> ListAsync(string user, CancellationToken ct) =>
        (await db.Set<ProjectEntity>().AsNoTracking().Where(p => p.UserId == user).OrderByDescending(p => p.UpdatedAt).Take(500).ToListAsync(ct)).Select(Record).ToArray();
    public async Task<ProjectRecord> SaveAsync(string user, string? id, ProjectWrite body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Name) || body.Name.Trim().Length > 120 || body.Goal is null || body.Instructions is null || body.Goal.Length > 1000 || body.Instructions.Length > 2000)
            throw new BadHttpRequestException("Name, goal or instructions exceed their limits.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var hash = SettingsUserLifecycleFence.HashUserId(user);
        await SettingsUserLifecycleFence.AcquireAsync(db, hash, ct);
        if (await db.UserErasureTombstones.AnyAsync(x => x.UserIdHash == hash, ct)) throw new BadHttpRequestException("User unavailable.", 404);
        var p = id is null ? new ProjectEntity { ProjectId = Guid.NewGuid().ToString("N"), UserId = user } : await OwnedAsync(user, id, ct);
        if (id is not null && body.Revision != p.Revision) throw new BadHttpRequestException("Project changed. Reload before saving.", 409);
        p.Name = body.Name.Trim(); p.Goal = body.Goal.Trim(); p.Instructions = body.Instructions.Trim(); p.Archived = body.Archived;
        if (id is null) p.FolderPath = await AvailableFolderPathAsync(user, p.Name, null, ct);
        p.UpdatedAt = DateTimeOffset.UtcNow; p.Revision++;
        if (id is null) { p.NextIndexAt = DateTimeOffset.UtcNow; db.Add(p); }
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Record(p);
    }
    public async Task<string[]> LinksAsync(string id, CancellationToken ct) => await db.Set<ProjectSourceEntity>().Where(x => x.ProjectId == id).Select(x => x.Path).ToArrayAsync(ct);
    public async Task<IReadOnlyList<ProjectRecord>> MembershipAsync(string user, string path, CancellationToken ct)
    {
        path = ProjectText.Path(path);
        var links = await db.Set<ProjectSourceEntity>().Where(x => x.Path == path).Select(x => x.ProjectId).ToArrayAsync(ct);
        var projects = await db.Set<ProjectEntity>().AsNoTracking().Where(x => x.UserId == user).ToListAsync(ct);
        var members = new List<ProjectRecord>();
        foreach (var project in projects)
        {
            if (project.FolderProvisioned)
            {
                if (Belongs(project, path, []) || links.Contains(project.ProjectId)) members.Add(Record(project));
            }
            else if (Belongs(project, path, []))
            {
                var folder = await FolderStatusAsync(user, project.ProjectId, true, ct);
                if (folder.Status == "ready" && ProjectText.Belongs(path, folder.FolderPath, []))
                    members.Add(Record(project) with { FolderPath = folder.FolderPath });
                else if (links.Contains(project.ProjectId)) members.Add(Record(project));
            }
            else if (links.Contains(project.ProjectId)) members.Add(Record(project));
        }
        return members;
    }
    public async Task LinkAsync(string user, string id, string path, bool remove, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await SettingsUserLifecycleFence.AcquireAsync(db, SettingsUserLifecycleFence.HashUserId(user), ct);
        await EnsureAssignmentUserAsync(user, ct);
        var p = await OwnedAsync(user, id, ct); path = ProjectText.Path(path);
        var row = await db.Set<ProjectSourceEntity>().SingleOrDefaultAsync(x => x.ProjectId == id && x.Path == path, ct);
        if (remove) { if (row is not null) db.Remove(row); }
        else if (row is null)
        {
            if (await db.Set<ProjectSourceEntity>().CountAsync(x => x.ProjectId == id, ct) >= 500) throw new BadHttpRequestException("Project source limit reached.");
            db.Add(new ProjectSourceEntity { ProjectId = id, Path = path });
        }
        p.NextIndexAt = DateTimeOffset.UtcNow; p.Revision++; p.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }
    public async Task<ProjectFilesResponse> FilesAsync(ProjectEntity p, CancellationToken ct, string? path = null, ProjectNoteWrite? note = null, bool provision = false, bool userOperation = false)
    {
        if (provision || note is not null)
        {
            p = await PrepareFolderAsync(p.UserId, p.ProjectId, userOperation, ct);
            if (provision) return new([], Folder: new(p.FolderPath!, "ready"));
        }
        var links = await LinksAsync(p.ProjectId, ct);
        if (path is not null && !Belongs(p, ProjectText.Path(path), links)) throw new BadHttpRequestException("Source not found.", 404);
        using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var root = (config["OpenParrot:WorkspaceBaseUrl"] ?? "http://localhost:5097").TrimEnd('/');
        var request = new ProjectFileRequest(Record(p).FolderPath, links, path, note, UserOperation: userOperation,
            ProjectId: p.ProjectId, ResolveLegacyFolder: p.FolderPath is null,
            RequireOwnership: p.FolderPath is not null && !p.FolderProvisioned);
        var files = new List<ProjectFile>(); var incomplete = false;
        do
        {
            using var response = await client.PostAsJsonAsync(root + "/api/internal/project-files/" + Uri.EscapeDataString(p.UserId), request, ct);
            if (!response.IsSuccessStatusCode) throw new BadHttpRequestException("Project files are unavailable or access was denied.", (int)response.StatusCode);
            var page = await response.Content.ReadFromJsonAsync<ProjectFilesResponse>(ct) ?? new([]);
            files.AddRange(page.Files); incomplete |= page.Incomplete;
            if (page.NextPath is null) break;
            if (request.AfterPath is not null && StringComparer.Ordinal.Compare(page.NextPath, request.AfterPath) <= 0)
                throw new InvalidOperationException("Project source scan did not advance.");
            request = request with { AfterPath = page.NextPath };
        } while (true);
        return new(files, incomplete);
    }
    public async Task<ProjectEmbeddingConfiguration> EmbeddingAsync(CancellationToken ct)
    {
        var row = await db.Set<ProjectEmbeddingEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == "default", ct);
        var embedding = row is null ? new ProjectEmbeddingConfiguration() : JsonSerializer.Deserialize<ProjectEmbeddingConfiguration>(row.ConfigurationJson, JsonSerializerOptions.Web) ?? new();
        if (!Enum.TryParse<LlmProviderKind>(embedding.Provider, out var provider)) return embedding;
        var connection = await db.ProviderSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Provider == embedding.Provider, ct);
        var url = ProviderOriginPolicy.ResolveEffectiveBaseUrl(provider, connection?.BaseUrl, config);
        var stamp = ProjectText.ConnectionVersion(url, connection?.UpdatedAt);
        return embedding with { ConnectionVersion = stamp, Generation = ProjectText.Hash(embedding.Generation + stamp) };
    }
    public async Task<ProjectEmbeddingConfiguration> SaveEmbeddingAsync(ProjectEmbeddingConfiguration body, CancellationToken ct)
    {
        if (body.Model is null || body.ModelVersion is null || body.DocumentPrefix is null || body.QueryPrefix is null || body.Provider is not ("" or "LMStudio" or "Ollama") || body.Model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) || body.Model.Length > 256 || body.ModelVersion.Length > 128
            || body.DocumentPrefix.Length > 500 || body.QueryPrefix.Length > 500 || (body.Provider != "" && (string.IsNullOrWhiteSpace(body.Model) || string.IsNullOrWhiteSpace(body.ModelVersion))))
            throw new BadHttpRequestException("Select a local provider, installed model and explicit model version.");
        body = body with { Generation = Guid.NewGuid().ToString("N"), ConnectionVersion = "" };
        var row = await db.Set<ProjectEmbeddingEntity>().FindAsync(["default"], ct);
        if (row is null) { row = new(); db.Add(row); }
        row.ConfigurationJson = JsonSerializer.Serialize(body, JsonSerializerOptions.Web);
        await db.SaveChangesAsync(ct);
        await db.Set<ProjectEntity>().ExecuteUpdateAsync(s => s.SetProperty(x => x.NextIndexAt, DateTimeOffset.UtcNow).SetProperty(x => x.IndexState, "pending"), ct);
        return await EmbeddingAsync(ct);
    }
    public async Task<ProjectEmbedResponse?> EmbedAsync(IReadOnlyList<string> inputs, bool query, CancellationToken ct, bool reportOversized = false)
    {
        if (string.IsNullOrEmpty((await EmbeddingAsync(ct)).Provider)) return null;
        using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await client.PostAsJsonAsync((config["OpenParrot:EgressBaseUrl"] ?? "http://localhost:5101").TrimEnd('/') + "/api/egress/projects/embed", new ProjectEmbedRequest(inputs, query), timeout.Token);
            if (reportOversized && (int)response.StatusCode == 422) throw new ProjectInputTooLongException();
            if (!response.IsSuccessStatusCode) return null;
            var result = await response.Content.ReadFromJsonAsync<ProjectEmbedResponse>(timeout.Token);
            if (result is null || result.Vectors.Count != inputs.Count || result.Vectors.Any(v => v is null || v.Length == 0 || v.Any(x => !float.IsFinite(x)))) return null;
            var dimensions = db.ChangeTracker.Entries<ProjectSectionEntity>().Select(x => x.Entity)
                .FirstOrDefault(x => x.Generation == result.Generation && x.Vector is not null)?.Vector?.Length
                ?? await db.Set<ProjectSectionEntity>().Where(x => x.Generation == result.Generation && x.Vector != null).Select(x => x.Vector!.Length).FirstOrDefaultAsync(ct);
            return dimensions != 0 && result.Vectors.Any(v => v.Length != dimensions) ? null : result;
        }
        catch (HttpRequestException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }
    private static readonly Meter Meter = new("OpenParrot.Projects");
    private static readonly Histogram<double> SearchDuration = Meter.CreateHistogram<double>("project.search.duration", "ms");
    private static readonly Counter<long> Searches = Meter.CreateCounter<long>("project.search.requests");
    private static readonly Counter<long> SearchErrors = Meter.CreateCounter<long>("project.search.errors");
    public async Task<ProjectSearchResponse> SearchAsync(string user, string id, ProjectSearchRequest query, CancellationToken ct, bool userOperation = false)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            var result = await SearchCoreAsync(user, id, query, ct, userOperation);
            Searches.Add(1, new KeyValuePair<string, object?>("mode", result.Mode));
            return result;
        }
        catch { SearchErrors.Add(1); throw; }
        finally { SearchDuration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
    }
    private async Task<ProjectSearchResponse> SearchCoreAsync(string user, string id, ProjectSearchRequest query, CancellationToken ct, bool userOperation)
    {
        if (query.Query is null || query.Query.Length > 1000 || query.Offset < 0 || (query.Path is null && string.IsNullOrWhiteSpace(query.Query))) throw new BadHttpRequestException("A bounded search query is required.");
        var p = await OwnedAsync(user, id, ct);
        // Semantic ranking uses the persisted index. Read current source text only for
        // candidate documents, rather than reopening the entire vault on every search.
        var verifiedSections = new List<ProjectSection>();
        var queryEmbedding = query.Path is null ? await EmbedAsync([query.Query], true, ct) : null;
        if (queryEmbedding is { Vectors.Count: 1 } && queryEmbedding.Generation == (await EmbeddingAsync(ct)).Generation)
        {
            var links = await LinksAsync(id, ct);
            var rows = await db.Set<ProjectSectionEntity>().AsNoTracking().Where(x => x.ProjectId == id && x.Generation == queryEmbedding.Generation && x.Vector != null).ToListAsync(ct);
            var candidates = rows.Where(x => Belongs(p, x.Path, links))
                .Select(x => new { Row = x, Score = Math.Max(0, ProjectText.Cosine(queryEmbedding.Vectors[0], x.Vector!)) + Math.Min(5, ProjectText.LexicalScore(query.Query, x.Path, x.Text)) * .1 })
                .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Row.Path, StringComparer.Ordinal).ThenBy(x => x.Row.Offset).Take(30);
            var verified = new Dictionary<string, ProjectFile?>();
            var found = new List<ProjectSection>(); var incompleteIndex = p.IndexState != "ready";
            foreach (var candidate in candidates)
            {
                if (!verified.TryGetValue(candidate.Row.Path, out var file))
                {
                    try { file = (await FilesAsync(p, ct, candidate.Row.Path, userOperation: userOperation)).Files.FirstOrDefault(); }
                    catch (BadHttpRequestException ex) when (ex.StatusCode is 403 or 404) { file = null; }
                    verified[candidate.Row.Path] = file;
                }
                if (file?.Text is null || file.Version != candidate.Row.Version) { incompleteIndex = true; continue; }
                found.Add(new(candidate.Row.Path, candidate.Row.Version, candidate.Row.Offset, candidate.Row.Text,
                    "vault://personal/" + string.Join('/', candidate.Row.Path.Split('/').Select(Uri.EscapeDataString)), candidate.Score));
                if (found.Count == 5) break;
            }
            if (incompleteIndex) await ChangedAsync(user, ct);
            if (found.Count > 0 && !incompleteIndex) return new("hybrid", found, false);
            verifiedSections.AddRange(found);
        }
        var current = await FilesAsync(p, ct, query.Path, userOperation: userOperation);
        var sections = current.Files.Where(x => x.Text is not null).SelectMany(x => ProjectText.Sections(x.Path, x.Text!)).ToArray();
        if (query.Path is not null)
        {
            var file = current.Files.FirstOrDefault(x => x.Path == query.Path && x.Text is not null);
            if (file is null) throw new BadHttpRequestException("Source unavailable.", 404);
            if (query.Version is not null && file.Version != query.Version) throw new BadHttpRequestException("Source changed. Search again.", 409);
            var start = Math.Min(query.Offset, file.Text!.Length);
            if (start < file.Text.Length && char.IsLowSurrogate(file.Text[start])) start--;
            var result = ProjectText.Sections(file.Path, file.Text[start..]).Take(1)
                .Select(s => s with { Offset = s.Offset + start, Version = file.Version }).ToArray();
            return new("read", result, current.Incomplete);
        }
        var embedding = queryEmbedding;
        var generation = (await EmbeddingAsync(ct)).Generation;
        var indexed = await db.Set<ProjectSectionEntity>().AsNoTracking().Where(x => x.ProjectId == id && x.Generation == generation).ToListAsync(ct);
        var byKey = indexed.ToDictionary(x => (x.Path, x.Version, x.Offset));
        var semantic = embedding is { Vectors.Count: 1 } && embedding.Generation == generation;
        var ranked = sections.Select(s =>
        {
            var lexical = ProjectText.LexicalScore(query.Query, s.Path, s.Text);
            var score = semantic && byKey.TryGetValue((s.Path, s.Version, s.Offset), out var entry) && entry.Vector is not null
                ? Math.Max(0, ProjectText.Cosine(embedding!.Vectors[0], entry.Vector)) + Math.Min(lexical, 5) * .1 : lexical * .1;
            return s with { Score = score };
        }).Concat(verifiedSections).Where(s => s.Score > 0).GroupBy(s => (s.Path, s.Version, s.Offset)).Select(g => g.OrderByDescending(s => s.Score).First())
            .OrderByDescending(s => s.Score).ThenBy(s => s.Path, StringComparer.Ordinal).ThenBy(s => s.Offset).Take(5).ToArray();
        var incomplete = current.Incomplete || sections.Any(s => !byKey.TryGetValue((s.Path, s.Version, s.Offset), out var entry) || entry.Vector is null);
        return new(semantic ? "hybrid" : "text", ranked, incomplete, !semantic ? "Semantic search unavailable; using text search." : incomplete ? "Some sources are awaiting indexing." : null);
    }
    public async Task<ProjectIndexStatus> StatusAsync(string user, string id, CancellationToken ct)
    {
        var p = await OwnedAsync(user, id, ct);
        var q = db.Set<ProjectSectionEntity>().Where(x => x.ProjectId == id);
        return new(p.IndexState, await q.Select(x => x.Path).Distinct().CountAsync(ct), await q.CountAsync(ct), p.LastIndexedAt);
    }
    public async Task ReindexAsync(string user, string id, CancellationToken ct)
    {
        var p = await OwnedAsync(user, id, ct); p.NextIndexAt = DateTimeOffset.UtcNow; p.IndexState = "pending"; p.Revision++;
        await db.SaveChangesAsync(ct);
    }
    public Task<int> ChangedAsync(string user, CancellationToken ct) => db.Set<ProjectEntity>().Where(x => x.UserId == user)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextIndexAt, DateTimeOffset.UtcNow).SetProperty(x => x.IndexState, "pending"), ct);
    public async Task IndexAsync(ProjectEntity p, CancellationToken ct)
    {
        var current = await FilesAsync(p, ct);
        var configuration = await EmbeddingAsync(ct);
        var generation = configuration.Generation;
        var existing = await db.Set<ProjectSectionEntity>().Where(x => x.ProjectId == p.ProjectId).ToListAsync(ct);
        var wanted = current.Files.Where(x => x.Text is not null).SelectMany(file =>
        {
            // Preserve model-sized subdivisions across retries and restarts.
            var saved = existing.Where(x => x.Path == file.Path && x.Version == file.Version && x.Generation == generation).OrderBy(x => x.Offset).ToArray();
            return saved.Length == 0 ? ProjectText.Sections(file.Path, file.Text!)
                : saved.Select(x => new ProjectSection(x.Path, x.Version, x.Offset, x.Text, "")).ToArray();
        }).ToArray();
        var keys = wanted.Select(x => (x.Path, x.Version, x.Offset)).ToHashSet();
        db.RemoveRange(existing.Where(x => !keys.Contains((x.Path, x.Version, x.Offset))));
        await db.SaveChangesAsync(ct);
        var queue = new Queue<ProjectSectionEntity>();
        foreach (var section in wanted)
        {
            var row = existing.FirstOrDefault(x => x.Path == section.Path && x.Offset == section.Offset && x.Version == section.Version);
            if (row is null)
            {
                row = new() { ProjectId = p.ProjectId, Path = section.Path, Version = section.Version, Offset = section.Offset, Text = section.Text };
                db.Add(row);
            }
            if (row.Text != section.Text) { row.Text = section.Text; row.Vector = null; }
            if (row.Generation != generation) { row.Generation = generation; row.Vector = null; }
            if (row.Vector is null)
            {
                row.Vector = existing.FirstOrDefault(x => x.Generation == generation && x.Vector != null && x.Text == row.Text)?.Vector;
                if (row.Vector is null) queue.Enqueue(row);
            }
        }
        var offline = string.IsNullOrEmpty(configuration.Provider);
        var calls = 0;
        while (!offline && calls++ < 64 && queue.TryDequeue(out var row))
        {
            try
            {
                var result = await EmbedAsync([row.Text], false, ct, reportOversized: true);
                row.Vector = result?.Generation == generation && result.Vectors.Count == 1 ? result.Vectors[0] : null;
                offline = row.Vector is null;
            }
            catch (ProjectInputTooLongException)
            {
                if (row.Text.Length <= 64) { offline = true; break; }
                var split = row.Text.Length / 2;
                if (char.IsLowSurrogate(row.Text[split])) split--;
                var tail = new ProjectSectionEntity { ProjectId = row.ProjectId, Path = row.Path, Version = row.Version,
                    Offset = row.Offset + split, Text = row.Text[split..], Generation = generation };
                row.Text = row.Text[..split];
                queue.Enqueue(row);
                // A subdivision can meet the start of the next overlapping source
                // section. Keep one row at that offset and preserve its full coverage.
                var overlap = db.Set<ProjectSectionEntity>().Local.FirstOrDefault(x => x.ProjectId == tail.ProjectId && x.Path == tail.Path && x.Version == tail.Version && x.Offset == tail.Offset);
                if (overlap is null) { db.Add(tail); queue.Enqueue(tail); }
                else if (overlap.Text.Length < tail.Text.Length)
                { overlap.Text = tail.Text; overlap.Vector = null; queue.Enqueue(overlap); }
            }
        }
        var pending = queue.Count > 0;
        p.LastIndexedAt = DateTimeOffset.UtcNow;
        p.NextIndexAt = DateTimeOffset.UtcNow.AddSeconds(pending && !offline ? 1 : 300);
        p.IndexState = offline ? "text" : pending ? "pending" : current.Incomplete ? "partial" : "ready";
        await db.SaveChangesAsync(ct);
    }
}

internal sealed class ProjectInputTooLongException : Exception;
