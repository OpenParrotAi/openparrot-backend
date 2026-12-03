using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Filesystem;

namespace OpenParrot.ToolRunner;

internal static class BoundedToolOutputArchive
{
    private const string ManifestName = ".openparrot-output-manifest.json";

    public static (string Base64, string Sha256)? Create(string root, OpenParrotToolRunnerPolicyOptions policy)
    {
        if (!Directory.Exists(root)) return null;
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var files = new List<(string Path, byte[] Bytes, string Sha256)>();
        long expanded = 0;
        try
        {
            using var filesystem = new RootedFileSystem().OpenRoot(rootFull);
            var entries = filesystem.Enumerate(recursive: true, rejectUnsafeEntries: true);
            if (entries.Count > policy.ArchiveEntryCount) throw Denied("output_archive_entries_exceeded", "The tool produced too many output entries.");
            foreach (var entry in entries.Where(entry => entry.Kind == RootedEntryKind.File))
            {
                if (string.Equals(entry.RelativePath, ManifestName, StringComparison.Ordinal))
                    throw Denied("output_archive_reserved_path", "The tool output uses a reserved archive path.");
                if (entry.Length is null || entry.Length < 0 || entry.Length > policy.ArchiveExpandedBytes - expanded)
                    throw Denied("output_archive_expansion_exceeded", "The tool output exceeds its size limit.");

                using var input = filesystem.OpenRead(entry.RelativePath, out var current);
                if (current.Length != entry.Length)
                    throw Denied("output_archive_unstable", "The tool output changed while it was being collected.");
                var fileBytes = ReadBounded(input, policy.ArchiveExpandedBytes - expanded, policy.ArchiveBufferBytes);
                if (fileBytes.LongLength != current.Length)
                    throw Denied("output_archive_unstable", "The tool output changed while it was being collected.");
                expanded = checked(expanded + fileBytes.LongLength);
                files.Add((entry.RelativePath, fileBytes, Convert.ToHexString(SHA256.HashData(fileBytes)).ToLowerInvariant()));
            }
        }
        catch (RootedFileSystemException ex)
        {
            throw Denied("output_archive_special_file", $"The tool output cannot be archived safely: {ex.Message}");
        }
        if (files.Count == 0) return null;

        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1,
                files = files.Select(file => new { path = file.Path, sha256 = file.Sha256, size = file.Bytes.LongLength })
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, ManifestName) { DataStream = new MemoryStream(manifestBytes, writable: false) });
            foreach (var file in files.OrderBy(file => file.Path, StringComparer.Ordinal))
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, file.Path) { DataStream = new MemoryStream(file.Bytes, writable: false) });
                if (output.Length > policy.OutputArchiveBytes) throw Denied("output_archive_too_large", "The tool output archive exceeds its size limit.");
            }
        }
        var bytes = output.ToArray();
        if (bytes.Length > policy.OutputArchiveBytes) throw Denied("output_archive_too_large", "The tool output archive exceeds its size limit.");
        return (Convert.ToBase64String(bytes), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    public static void Cleanup(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private static byte[] ReadBounded(Stream input, long remaining, int bufferBytes)
    {
        using var output = new MemoryStream();
        var buffer = new byte[bufferBytes];
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) return output.ToArray();
            if (output.Length > remaining - read)
                throw Denied("output_archive_expansion_exceeded", "The tool output exceeds its size limit.");
            output.Write(buffer, 0, read);
        }
    }
    private static WorkerPolicyException Denied(string code, string message) => new(code, message);
}
