using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Data;

namespace OpenParrot.Shared.Attachments;

/// <summary>Connect-owned, fail-closed attachment garbage collector.</summary>
public sealed class AttachmentRetentionPruner(
    IConfiguration config,
    IHttpClientFactory httpClientFactory,
    ILogger<AttachmentRetentionPruner> logger)
{
    private readonly string _rootPath = AttachmentStorageLocator.ResolveRootPath(config);
    private static readonly EnumerationOptions SafeEnumeration = new()
    { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };

    public async Task<int> DeleteExpiredUnreferencedFilesAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_rootPath)) return 0;

        HashSet<string> referencedKeys;
        try
        {
            referencedKeys = await LoadAllReferencesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException)
        {
            logger.LogWarning(ex, "Attachment cleanup skipped because an owner reference service was unavailable or returned invalid data.");
            return 0;
        }

        var deleted = 0;
        foreach (var filePath in Directory.EnumerateFiles(_rootPath, "*", SafeEnumeration))
        {
            var relative = Path.GetRelativePath(_rootPath, filePath).Replace('\\', '/');
            if (IsErasureMarker(relative)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (File.GetLastWriteTimeUtc(filePath) >= cutoff.UtcDateTime) continue;
            var key = Path.GetRelativePath(_rootPath, Path.GetFullPath(filePath)).Replace(Path.DirectorySeparatorChar, '/');
            if (referencedKeys.Contains(key)) continue;
            try { EnsureNoLinks(_rootPath, filePath); File.Delete(filePath); deleted++; }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
        }

        DeleteEmptyDirectories();
        return deleted;
    }

    public async Task EraseUserFilesAsync(UserAttachmentErasureRequest request, CancellationToken ct)
    {
        var root = Path.GetFullPath(_rootPath);
        var hash = UserErasureFence.Hash(request.UserId);
        var marker = Path.Combine(root, ".erasure-tombstones", hash);
        EnsureNoLinks(root, marker);
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        await File.WriteAllTextAsync(marker, "", ct);
        foreach (var agentId in request.OwnedAgentIds)
        {
            var agentMarker = Path.Combine(root, ".erasure-agent-tombstones", UserErasureFence.Hash($"AgentId:{agentId}"));
            EnsureNoLinks(root, agentMarker);
            Directory.CreateDirectory(Path.GetDirectoryName(agentMarker)!);
            await File.WriteAllTextAsync(agentMarker, "", ct);
        }
        // Failure to load either owner's complete references aborts this attempt.
        var referenced = await LoadAllReferencesAsync(ct);
        var ownedRoot = Path.Combine(root, ".users", hash);
        EnsureNoLinks(root, ownedRoot);
        var segments = request.OwnedAgentIds.Select(id =>
        {
            var segment = new string(id.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray());
            if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".." or ".users" or ".erasure-tombstones" or ".erasure-agent-tombstones")
                throw new InvalidOperationException("Invalid legacy attachment owner.");
            return segment;
        }).ToArray();
        // External channel senders can have uploads under their own subject
        // directory for a personal agent that is being removed.
        var usersRoot = Path.Combine(root, ".users");
        EnsureNoLinks(root, usersRoot);
        var subjects = Directory.Exists(usersRoot)
            ? Directory.EnumerateDirectories(usersRoot, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }).ToArray()
            : [];
        var roots = new[] { ownedRoot }.Concat(segments.Select(segment => Path.Combine(root, segment)))
            .Concat(subjects.SelectMany(subject => segments.Select(segment => Path.Combine(subject, segment))));
        var candidates = request.StorageKeys.Concat(roots.SelectMany(directory =>
        {
            EnsureNoLinks(root, directory);
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "*", SafeEnumeration)
                    .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                : [];
        })).Distinct(StringComparer.Ordinal);
        foreach (var key in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsValidStorageKey(key) || IsErasureMarker(key.Replace('\\', '/')))
                throw new InvalidOperationException("Invalid attachment erasure key.");
            var normalized = key.Replace('\\', '/');
            var path = Path.GetFullPath(Path.Combine(root, normalized));
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("Attachment path is outside storage.");
            EnsureNoLinks(root, path);
            if (!referenced.Contains(normalized)) File.Delete(path);
        }
    }

    public static void EnsureNoLinks(string root, string path)
    {
        var current = Path.GetFullPath(path);
        var boundary = Path.GetFullPath(root);
        if (current != boundary && !current.StartsWith(boundary + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Attachment path is outside storage.");
        while (true)
        {
            if (new FileInfo(current).LinkTarget is not null || new DirectoryInfo(current).LinkTarget is not null)
                throw new InvalidOperationException("Attachment storage links are not permitted.");
            if (current == boundary) break;
            current = Path.GetDirectoryName(current) ?? throw new InvalidOperationException("Invalid storage boundary.");
        }
    }

    private async Task<HashSet<string>> LoadAllReferencesAsync(CancellationToken cancellationToken)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        var route = (config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092").TrimEnd('/');
        var session = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
        await LoadPagesAsync($"{route}/api/route/internal/attachment-references", references, cancellationToken);
        await LoadPagesAsync($"{session}/api/session/internal/attachment-references", references, cancellationToken);
        return references;
    }

    private async Task LoadPagesAsync(string endpoint, ISet<string> references, CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var url = $"{endpoint}?limit=1000" + (cursor is null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}");
            using var response = await client.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<AttachmentReferencePage>(cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException("Attachment reference response was empty.");
            if (page.StorageKeys is null || page.StorageKeys.Any(key => !IsValidStorageKey(key)))
            {
                throw new InvalidOperationException("Attachment reference response contained an invalid storage key.");
            }
            foreach (var key in page.StorageKeys) references.Add(key.Replace('\\', '/'));
            cursor = page.NextCursor;
            if (!string.IsNullOrWhiteSpace(cursor) && !seenCursors.Add(cursor))
            {
                throw new InvalidOperationException("Attachment reference response repeated a pagination cursor.");
            }
        }
        while (!string.IsNullOrWhiteSpace(cursor));
    }

    private static bool IsValidStorageKey(string key)
    {
        var normalized = key.Replace('\\', '/');
        return !string.IsNullOrWhiteSpace(normalized)
            && !Path.IsPathRooted(normalized)
            && normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).All(segment => segment is not "." and not "..");
    }

    private static bool IsErasureMarker(string key) => key.StartsWith(".erasure-tombstones/", StringComparison.Ordinal)
        || key.StartsWith(".erasure-agent-tombstones/", StringComparison.Ordinal);

    private void DeleteEmptyDirectories()
    {
        foreach (var directory in Directory.EnumerateDirectories(_rootPath, "*", SafeEnumeration).OrderByDescending(path => path.Length))
        {
            try { Directory.Delete(directory); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
