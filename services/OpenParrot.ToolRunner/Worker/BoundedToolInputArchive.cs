using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.ToolRunner;

internal static class BoundedToolInputArchive
{
    private const string ManifestName = ".openparrot-input-manifest.json";

    public static string? Extract(ToolWorkerExecutionRequest request, string workspaceRoot, OpenParrotToolRunnerPolicyOptions policy)
    {
        if (string.IsNullOrWhiteSpace(request.InputArchiveBase64)) return null;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(request.InputArchiveBase64); }
        catch (FormatException) { throw Denied("input_archive_invalid", "The tool input archive is invalid."); }
        if (bytes.Length is 0 || bytes.Length > policy.InputArchiveBytes) throw Denied("input_archive_too_large", "The tool input archive exceeds its size limit.");
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (request.InputArchiveSha256?.Length != 64 || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(digest), System.Text.Encoding.ASCII.GetBytes(request.InputArchiveSha256.ToLowerInvariant())))
            throw Denied("input_archive_digest_mismatch", "The tool input archive digest is invalid.");

        var executionRoot = Path.GetFullPath(Path.Combine(workspaceRoot, "inputs", request.Execution.ExecutionId));
        EnsureInside(executionRoot, workspaceRoot);
        Directory.CreateDirectory(executionRoot);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var extracted = new Dictionary<string, string>(StringComparer.Ordinal);
        long expanded = 0;
        using var source = new MemoryStream(bytes, writable: false);
        using var reader = new TarReader(source, leaveOpen: false);
        TarEntry? entry;
        var count = 0;
        while ((entry = reader.GetNextEntry(copyData: false)) is not null)
        {
            if (++count > policy.ArchiveEntryCount) throw Denied("input_archive_entries_exceeded", "The tool input archive has too many entries.");
            var path = Normalize(entry.Name);
            if (!seen.Add(path)) throw Denied("input_archive_duplicate_path", "The tool input archive contains duplicate paths.");
            if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink or TarEntryType.BlockDevice or TarEntryType.CharacterDevice or TarEntryType.Fifo)
                throw Denied("input_archive_special_file", "The tool input archive contains a prohibited entry.");
            var target = Path.GetFullPath(Path.Combine(executionRoot, path));
            EnsureInside(target, executionRoot);
            if (entry.EntryType is TarEntryType.Directory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null)
                throw Denied("input_archive_special_file", "The tool input archive contains a prohibited entry.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[policy.ArchiveBufferBytes];
            while (true)
            {
                var read = entry.DataStream.Read(buffer);
                if (read == 0) break;
                expanded = checked(expanded + read);
                if (expanded > policy.ArchiveExpandedBytes) throw Denied("input_archive_expansion_exceeded", "The tool input archive expands beyond its limit.");
                output.Write(buffer, 0, read);
                hash.AppendData(buffer, 0, read);
            }
            extracted[path] = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        }
        VerifyManifest(executionRoot, extracted);
        return executionRoot;
    }

    public static void Cleanup(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private static void VerifyManifest(string root, IReadOnlyDictionary<string, string> extracted)
    {
        var manifestPath = Path.Combine(root, ManifestName);
        if (!File.Exists(manifestPath)) throw Denied("input_archive_manifest_missing", "The tool input archive manifest is missing.");
        ToolInputManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<ToolInputManifest>(File.ReadAllBytes(manifestPath), new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (JsonException) { throw Denied("input_archive_manifest_invalid", "The tool input archive manifest is invalid."); }
        if (manifest?.Version != 1 || manifest.Files is null || manifest.Files.Count != extracted.Count - 1)
            throw Denied("input_archive_manifest_invalid", "The tool input archive manifest is invalid.");
        var expected = manifest.Files.ToDictionary(x => Normalize(x.Path), x => x.Sha256.ToLowerInvariant(), StringComparer.Ordinal);
        foreach (var pair in extracted.Where(x => x.Key != ManifestName))
        {
            if (!expected.TryGetValue(pair.Key, out var hash) || hash.Length != 64 || !string.Equals(hash, pair.Value, StringComparison.Ordinal))
                throw Denied("input_archive_manifest_mismatch", "The tool input archive does not match its manifest.");
        }
    }

    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(normalized) || Path.IsPathRooted(normalized) || normalized.Split('/').Any(x => x is "" or "." or "..") || normalized.Any(char.IsControl))
            throw Denied("input_archive_path_invalid", "The tool input archive contains an invalid path.");
        return normalized;
    }
    private static void EnsureInside(string path, string root)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw Denied("input_archive_path_invalid", "The tool input archive contains an invalid path.");
    }
    private static WorkerPolicyException Denied(string code, string message) => new(code, message);
    private sealed record ToolInputManifest(int Version, IReadOnlyList<ToolInputManifestFile> Files);
    private sealed record ToolInputManifestFile(string Path, string Sha256);
}
