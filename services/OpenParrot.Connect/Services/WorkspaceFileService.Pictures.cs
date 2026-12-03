using System.Text;
using System.Text.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Filesystem;

namespace OpenParrot.Connect.Services;

public sealed partial class WorkspaceFileService
{
    public const int MaxPictureBytes = 20 * 1024 * 1024;
    private const string Pictures = "_pictures";
    private const string PictureMetadata = "_pictures/.metadata";
    private static readonly JsonSerializerOptions PictureJson = new(JsonSerializerDefaults.Web);
    private sealed record PictureMetadataRecord(int SchemaVersion, WorkspacePicture Picture);

    private static bool IsPicturePath(string path) => path.Equals(Pictures, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Pictures + "/", StringComparison.OrdinalIgnoreCase);
    private static bool IsPictureMetadata(string path) => path.Equals(PictureMetadata, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(PictureMetadata + "/", StringComparison.OrdinalIgnoreCase);

    public static string[] NormalizePictureTags(IEnumerable<string>? tags)
    {
        var normalized = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in tags ?? [])
        {
            if (raw is null || raw.Length > 256) throw PictureError("Invalid picture hashtag.");
            var tag = raw.Trim().TrimStart('#').Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            if (tag.Length is < 1 or > 64 || tag.EnumerateRunes().Any(r => !Rune.IsLetterOrDigit(r) && r.Value is not '-' and not '_'))
                throw PictureError("Hashtags may contain up to 64 letters, numbers, hyphens and underscores.");
            normalized.Add(tag);
            if (normalized.Count > 20) throw PictureError("A picture may have at most 20 hashtags.");
        }
        return normalized.Order(StringComparer.Ordinal).ToArray();
    }

    private static WorkspaceAccessException PictureError(string message, int status = 400) => new(message, status);
    private static string PictureName(string name)
    {
        if (name.Length is < 1 or > 180 || name[0] == '.' || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
            throw PictureError("Invalid picture filename.");
        if (Path.GetExtension(name).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".gif"))
            throw PictureError("Unsupported picture format.");
        return name;
    }

    private void RequirePictures(UserVaultProfile profile, string workspaceId, bool write)
    {
        EnsureWorkspace(profile, workspaceId);
        if (!Guid.TryParse(workspaceId, out var requestedId) || !Guid.TryParse(profile.WorkspaceId, out var ownId) || requestedId != ownId)
            throw PictureError("Personal Vault pictures are unavailable.", 403);
        if (!profile.IsRuntimePersonalVault || IsDenied(profile, Pictures)) throw PictureError("Personal Vault pictures are unavailable.", 403);
        // Dedicated picture operations still respect the user's storage policy.
        if (write) EnsureWriteAllowed(profile, Pictures, allowPictures: true);
    }

    public void CheckPictureUpload(UserVaultProfile profile, string workspaceId)
        => RequirePictures(profile, workspaceId, true);

    public WorkspacePicture StorePicture(UserVaultProfile profile, string workspaceId, string originalName,
        byte[] bytes, string contentType, int width, int height, string[] tags)
    {
        using var mutation = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        RequirePictures(profile, workspaceId, true);
        var normalized = NormalizePictureTags(tags);
        if (bytes.Length is < 1 or > MaxPictureBytes || width is < 1 or > 2048 || height is < 1 or > 2048
            || contentType is not ("image/png" or "image/jpeg")) throw PictureError("Invalid normalized picture.");
        var stem = NormalizeSlug(Path.GetFileNameWithoutExtension(originalName), "picture");
        stem = stem[..Math.Min(stem.Length, 70)];
        var name = $"{stem}-{Guid.NewGuid():N}{(contentType == "image/jpeg" ? ".jpg" : ".png")}";
        EnsureWriteAllowed(profile, Pictures + "/" + name, allowPictures: true);
        var picture = new WorkspacePicture("/" + Pictures + "/" + name, name, contentType, width, height,
            bytes.Length, normalized, Guid.NewGuid().ToString("N"));
        var metadata = JsonSerializer.Serialize(new PictureMetadataRecord(1, picture), PictureJson);
        EnsureWriteCapacity(profile, bytes.Length + Encoding.UTF8.GetByteCount(metadata));
        using var session = OpenWorkspace(profile);
        if (session.TryGetEntry(Pictures, out var existing) && existing!.Kind != RootedEntryKind.Directory)
            throw PictureError("The _pictures path is occupied by a file.", 409);
        session.CreateDirectory(PictureMetadata);
        session.WriteFile(Pictures + "/" + name, false, stream => stream.Write(bytes));
        try { session.WriteAllText(PictureMetadata + "/" + name + ".json", metadata, false, Utf8NoBom); }
        catch { session.Delete(Pictures + "/" + name); throw; }
        return picture;
    }

    private static WorkspacePicture ReadPicture(UserVaultProfile profile, IRootedFileSystemSession session, string name)
    {
        var path = Pictures + "/" + PictureName(name);
        if (IsDenied(profile, path)) throw PictureError("Picture access is denied.", 403);
        var entry = session.GetEntry(path);
        if (entry.Kind != RootedEntryKind.File || entry.Length is < 1 or > MaxPictureBytes) throw PictureError("Invalid stored picture.");
        var metadataPath = PictureMetadata + "/" + name + ".json";
        if (session.TryGetEntry(metadataPath, out var metadata))
        {
            if (metadata!.Length > 16 * 1024) throw PictureError("Invalid picture metadata.", 409);
            try
            {
                var record = JsonSerializer.Deserialize<PictureMetadataRecord>(session.ReadAllText(metadataPath), PictureJson);
                if (record is not { SchemaVersion: 1 } || record.Picture is null || record.Picture.FileName != name
                    || record.Picture.Width is < 0 or > 2048 || record.Picture.Height is < 0 or > 2048
                    || record.Picture.ContentType is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif")
                    || string.IsNullOrEmpty(record.Picture.Version)) throw PictureError("Invalid picture metadata.", 409);
                return record.Picture with { Path = "/" + Pictures + "/" + name, Size = entry.Length ?? 0, Tags = NormalizePictureTags(record.Picture.Tags) };
            }
            catch (JsonException) { throw PictureError("Invalid picture metadata.", 409); }
        }
        return new("/" + Pictures + "/" + name, name, Path.GetExtension(name).ToLowerInvariant() switch {
            ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/png"
        }, 0, 0, entry.Length ?? 0, [], "unmanaged");
    }

    public WorkspacePicturePage ListPictures(UserVaultProfile profile, string workspaceId, string? query, string[]? tags, int offset = 0, int limit = 24)
    {
        RequirePictures(profile, workspaceId, false);
        if (offset < 0 || limit is < 1 or > 100 || query?.Length > 200) throw PictureError("Invalid picture search.");
        var filter = NormalizePictureTags(tags);
        using var session = OpenWorkspace(profile);
        if (!session.TryGetEntry(Pictures, out _)) return new([], 0, offset, limit);
        var result = new List<WorkspacePicture>();
        foreach (var entry in session.Enumerate(Pictures).OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            if (entry.Kind != RootedEntryKind.File || !string.IsNullOrWhiteSpace(query) && !entry.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var picture = ReadPicture(profile, session, entry.Name);
                if (filter.All(tag => picture.Tags.Contains(tag, StringComparer.Ordinal))) result.Add(picture);
            }
            catch (WorkspaceAccessException) { /* Unmanaged unsupported files are not pictures. */ }
        }
        return new(result.Skip(offset).Take(limit).ToArray(), result.Count, offset, limit);
    }

    public string[] PictureTags(UserVaultProfile profile, string workspaceId)
    {
        RequirePictures(profile, workspaceId, false);
        using var session = OpenWorkspace(profile);
        if (!session.TryGetEntry(Pictures, out _)) return [];
        var tags = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in session.Enumerate(Pictures).Where(e => e.Kind == RootedEntryKind.File))
        {
            try { tags.UnionWith(ReadPicture(profile, session, entry.Name).Tags); }
            catch (WorkspaceAccessException) { }
        }
        return tags.ToArray();
    }

    public WorkspacePictureContent ReadPictureContent(UserVaultProfile profile, string workspaceId, string name)
    {
        RequirePictures(profile, workspaceId, false);
        using var session = OpenWorkspace(profile);
        var picture = ReadPicture(profile, session, name);
        using var stream = session.OpenRead(Pictures + "/" + name);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = stream.Read(buffer)) > 0)
        {
            if (output.Length + count > MaxPictureBytes) throw PictureError("Picture is too large.");
            output.Write(buffer, 0, count);
        }
        return new(picture.ContentType, output.ToArray());
    }

    public WorkspacePicture UpdatePictureTags(UserVaultProfile profile, string workspaceId, string name, WorkspacePictureTags request)
    {
        using var mutation = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        RequirePictures(profile, workspaceId, true);
        using var session = OpenWorkspace(profile);
        EnsureWriteAllowed(profile, Pictures + "/" + PictureName(name), allowPictures: true);
        var current = ReadPicture(profile, session, name);
        if (request.ExpectedVersion != current.Version) throw PictureError("Picture tags changed. Reload before saving.", 409);
        var updated = current with { Tags = NormalizePictureTags(request.Tags), Version = Guid.NewGuid().ToString("N") };
        var json = JsonSerializer.Serialize(new PictureMetadataRecord(1, updated), PictureJson);
        EnsureWriteCapacity(profile, Encoding.UTF8.GetByteCount(json));
        session.WriteAllText(PictureMetadata + "/" + name + ".json", json, true, Utf8NoBom);
        return updated;
    }

    public void DeletePicture(UserVaultProfile profile, string workspaceId, string name)
    {
        using var mutation = WorkspaceMutationLock.Enter(profile.UserId, profile.WorkspaceId);
        RequirePictures(profile, workspaceId, true);
        using var session = OpenWorkspace(profile);
        EnsureWriteAllowed(profile, Pictures + "/" + PictureName(name), allowPictures: true);
        session.Delete(Pictures + "/" + name);
        var metadata = PictureMetadata + "/" + name + ".json";
        if (session.TryGetEntry(metadata, out _)) session.Delete(metadata);
    }
}
