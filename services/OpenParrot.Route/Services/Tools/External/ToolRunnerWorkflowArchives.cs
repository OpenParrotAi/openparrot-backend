using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Filesystem;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.Route.Services.Tools.External;

public sealed class ToolRunnerWorkflowArchives(
    IWorkflowArtifactStore artifacts,
    IWorkspacePathGuard workspaceGuard,
    OpenParrotToolRunnerPolicyOptions policy)
{
    private const string InputManifest = ".openparrot-input-manifest.json";
    private const string OutputManifest = ".openparrot-output-manifest.json";

    public byte[]? CreateInputArchive(string? planId, string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(planId) || string.IsNullOrWhiteSpace(nodeId)) return null;
        var scope = artifacts.GetAccessScope(planId, nodeId);
        var files = new List<(string Path, byte[] Bytes, string Hash)>();
        long totalBytes = 0;
        foreach (var allowed in scope.ReadOnlyPaths)
        {
            if (File.Exists(allowed)) AddFile(allowed, Path.GetFileName(allowed));
            else if (Directory.Exists(allowed))
            {
                foreach (var path in Directory.EnumerateFiles(allowed, "*", SearchOption.AllDirectories))
                    AddFile(path, $"{Path.GetFileName(allowed)}/{Path.GetRelativePath(allowed, path).Replace('\\', '/')}");
            }
        }
        if (files.Count == 0) return null;
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, files = files.Select(file => new { path = file.Path, sha256 = file.Hash }) }, JsonSerializerOptions.Web);
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, InputManifest) { DataStream = new MemoryStream(manifest, false) });
            foreach (var file in files) writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, file.Path) { DataStream = new MemoryStream(file.Bytes, false) });
        }
        return output.Length <= policy.InputArchiveBytes ? output.ToArray() : throw new InvalidOperationException("Workflow tool input archive is too large.");

        void AddFile(string fullPath, string logicalPath)
        {
            if (files.Count >= policy.ArchiveEntryCount) throw new InvalidOperationException("Workflow tool input archive has too many files.");
            var info = new FileInfo(fullPath);
            if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Workflow tool input contains a prohibited link.");
            totalBytes = checked(totalBytes + info.Length);
            if (totalBytes > policy.ArchiveExpandedBytes) throw new InvalidOperationException("Workflow tool input archive is too large.");
            var bytes = File.ReadAllBytes(fullPath);
            var path = $"inputs/{files.Count:D4}-{Normalize(logicalPath)}";
            files.Add((path, bytes, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()));
        }
    }

    public void ExtractOutputArchive(string planId, string nodeId, byte[] archive, string expectedSha256, string executionId)
    {
        if (archive.Length <= 0 || archive.Length > policy.OutputArchiveBytes) throw new InvalidOperationException("Tool output archive exceeds its size limit.");
        var digest = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        if (expectedSha256.Length != 64 || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(digest), System.Text.Encoding.ASCII.GetBytes(expectedSha256.ToLowerInvariant())))
            throw new InvalidOperationException("Tool output archive digest mismatch.");

        var extracted = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        byte[]? manifestBytes = null;
        long expandedBytes = 0;
        using (var reader = new TarReader(new MemoryStream(archive, false)))
        {
            TarEntry? entry;
            while ((entry = reader.GetNextEntry(copyData: false)) is not null)
            {
                if (extracted.Count >= policy.ArchiveEntryCount) throw new InvalidOperationException("Tool output archive has too many files.");
                var path = Normalize(entry.Name);
                if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink or TarEntryType.BlockDevice or TarEntryType.CharacterDevice or TarEntryType.Fifo)
                    throw new InvalidOperationException("Tool output archive contains a prohibited entry.");
                if (entry.EntryType is TarEntryType.Directory) continue;
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null) throw new InvalidOperationException("Tool output archive contains an invalid entry.");
                using var bytes = ReadBounded(entry.DataStream, policy.ArchiveExpandedBytes - expandedBytes);
                expandedBytes = checked(expandedBytes + bytes.Length);
                if (expandedBytes > policy.ArchiveExpandedBytes) throw new InvalidOperationException("Tool output archive expands beyond its limit.");
                if (path == OutputManifest)
                {
                    if (manifestBytes is not null) throw new InvalidOperationException("Tool output archive contains a duplicate manifest.");
                    manifestBytes = bytes.ToArray();
                }
                else if (!extracted.TryAdd(path, bytes.ToArray())) throw new InvalidOperationException("Tool output archive contains duplicate paths.");
            }
        }
        var manifest = manifestBytes is null ? null : JsonSerializer.Deserialize<ArchiveManifest>(manifestBytes, JsonSerializerOptions.Web);
        if (manifest?.Version != 1 || manifest.Files is null || manifest.Files.Count != extracted.Count) throw new InvalidOperationException("Tool output archive manifest is invalid.");
        Dictionary<string, ArchiveManifestFile> expected;
        try
        {
            expected = manifest.Files.ToDictionary(file => Normalize(file.Path), StringComparer.Ordinal);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("Tool output archive manifest contains duplicate paths.", ex);
        }
        foreach (var file in extracted)
        {
            if (!expected.TryGetValue(file.Key, out var declaration)
                || declaration.Size != file.Value.LongLength
                || !string.Equals(declaration.Sha256, Convert.ToHexString(SHA256.HashData(file.Value)).ToLowerInvariant(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Tool output archive manifest mismatch.");
        }

        var outputRoot = artifacts.GetNodePaths(planId, nodeId).OutputDirectoryWorkspacePath;
        var stage = $"{outputRoot}/.toolrunner-{Normalize(executionId)}";
        using var workspace = workspaceGuard.OpenWorkspace();
        workspace.CreateDirectory(stage);
        try
        {
            foreach (var file in extracted)
            {
                var staged = $"{stage}/{file.Key}";
                var parent = Path.GetDirectoryName(staged)?.Replace('\\', '/');
                if (!string.IsNullOrEmpty(parent)) workspace.CreateDirectory(parent);
                workspace.WriteFile(staged, false, stream => stream.Write(file.Value));
            }
            foreach (var file in extracted)
            {
                var target = $"{outputRoot}/{file.Key}";
                if (workspace.TryGetEntry(target, out _)) throw new InvalidOperationException("Tool output conflicts with an existing workflow artifact.");
            }
            foreach (var file in extracted.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                var target = $"{outputRoot}/{file.Key}";
                var parent = Path.GetDirectoryName(target)?.Replace('\\', '/');
                if (!string.IsNullOrEmpty(parent)) workspace.CreateDirectory(parent);
                workspace.Move($"{stage}/{file.Key}", target);
            }
        }
        finally
        {
            if (workspace.TryGetEntry(stage, out _)) workspace.Delete(stage, recursive: true);
        }
    }

    private MemoryStream ReadBounded(Stream input, long remaining)
    {
        var output = new MemoryStream();
        var buffer = new byte[policy.ArchiveBufferBytes];
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) return output;
            if (output.Length > remaining - read)
            {
                output.Dispose();
                throw new InvalidOperationException("Tool output archive expands beyond its limit.");
            }
            output.Write(buffer, 0, read);
        }
    }

    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(normalized) || Path.IsPathRooted(normalized) || normalized.Split('/').Any(segment => segment is "" or "." or "..") || normalized.Any(char.IsControl))
            throw new InvalidOperationException("Archive path is invalid.");
        return normalized;
    }
    private sealed record ArchiveManifest(int Version, IReadOnlyList<ArchiveManifestFile> Files);
    private sealed record ArchiveManifestFile(string Path, string Sha256, long Size);
}
