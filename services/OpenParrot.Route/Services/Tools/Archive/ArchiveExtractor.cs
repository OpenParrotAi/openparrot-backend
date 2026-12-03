using System.IO.Compression;
using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Workspace;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Compressors;
using SharpCompress.Readers;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;
using SharpCompress.Writers.Tar;
using SharpCompress.Writers.Zip;

namespace OpenParrot.Route.Services.Tools.Archive;

/// <summary>
/// Owns extraction of ZIP / TAR / TAR.GZ / GZ / BZ2 / RAR / 7Z archives with
/// safety limits (max entries, max uncompressed bytes, no symlink targets,
/// entries must stay inside the destination). Replaces the
/// <c>ExecuteFileExtract / DetectArchiveFormat / WriteEntryStreamToFile</c>
/// trio previously embedded in <c>ToolExecutor</c>.
/// </summary>
public interface IArchiveExtractor
{
    string Extract(string agentId, string argumentsJson, string? workflowArtifactPlanId = null, string? workflowArtifactNodeId = null);
}

public sealed class ArchiveExtractor : IArchiveExtractor
{
    private const long DefaultMaxUncompressedBytes = 512L * 1024 * 1024;
    private const int DefaultMaxEntries = 10_000;

    private readonly IConfiguration _config;
    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly IWorkflowArtifactStore _artifactStore;

    public ArchiveExtractor(IConfiguration config, IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
    {
        _config = config;
        _workspaceGuard = workspaceGuard;
        _artifactStore = artifactStore;
    }

    public string Extract(string agentId, string argumentsJson, string? workflowArtifactPlanId = null, string? workflowArtifactNodeId = null)
    {
        using var document = JsonArgs.Parse(argumentsJson);
        var root = document.RootElement;
        var requestedPath = root.GetProperty("path").GetString();
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            throw new ToolUsageException("archive_path_blank", ToolExecutionFailureKind.InvalidArguments, "The archive path must not be empty.", "path");
        }

        var requestedDestination = root.TryGetProperty("destination", out var destProp) && destProp.ValueKind == JsonValueKind.String
            ? destProp.GetString()
            : null;
        var overwrite = root.TryGetProperty("overwrite", out var overwriteProp)
            && overwriteProp.ValueKind == JsonValueKind.True;
        var maxBytes = root.TryGetProperty("maxBytes", out var maxBytesProp)
            && maxBytesProp.ValueKind == JsonValueKind.Number
            && maxBytesProp.TryGetInt64(out var parsedMaxBytes)
            && parsedMaxBytes > 0
            ? parsedMaxBytes
            : DefaultMaxUncompressedBytes;
        var maxEntries = root.TryGetProperty("maxEntries", out var maxEntriesProp)
            && maxEntriesProp.ValueKind == JsonValueKind.Number
            && maxEntriesProp.TryGetInt32(out var parsedMaxEntries)
            && parsedMaxEntries > 0
            ? parsedMaxEntries
            : DefaultMaxEntries;

        var archivePath = _workspaceGuard.ResolveWorkspacePath(requestedPath);
        var archiveRelativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requestedPath);
        try
        {
            _artifactStore.EnsureWorkflowReadAllowed(workflowArtifactPlanId, workflowArtifactNodeId, archivePath);
        }
        catch (WorkflowArtifactReadDeniedException)
        {
            return WorkflowReadDeniedResult.Serialize(new Dictionary<string, object?>
            {
                ["archivePath"] = requestedPath,
                ["destination"] = requestedDestination,
                ["entriesExtracted"] = 0,
                ["bytesWritten"] = 0,
                ["skippedExisting"] = 0,
                ["skippedLinks"] = 0,
                ["overwrite"] = overwrite
            }, mutationApplied: false);
        }
        using var workspace = _workspaceGuard.OpenWorkspace();
        if (!workspace.TryGetEntry(archiveRelativePath, out var archiveEntry)
            || archiveEntry!.Kind != OpenParrot.Shared.Filesystem.RootedEntryKind.File)
        {
            throw new ToolUsageException("archive_unavailable", ToolExecutionFailureKind.InvalidResource, "The requested archive is unavailable.", "path", "Use folder_view or file_glob to discover an available archive.");
        }

        var format = ArchiveFormatDetector.DetectFromPath(archiveRelativePath);

        string destinationRequested;
        if (string.IsNullOrWhiteSpace(requestedDestination))
        {
            var parent = Path.GetDirectoryName(archiveRelativePath.Replace('/', Path.DirectorySeparatorChar))
                ?? throw new ToolTerminalException("archive_parent_unavailable", ToolExecutionFailureKind.Internal, "The archive destination could not be determined.");
            destinationRequested = parent;
        }
        else
        {
            destinationRequested = requestedDestination;
        }

        _workspaceGuard.EnsureWritableWorkspacePath(agentId, destinationRequested);
        var destinationPath = _workspaceGuard.ResolveWorkspacePath(destinationRequested);
        var destinationRelativePath = _workspaceGuard.ResolveWorkspaceRelativePath(destinationRequested);
        _artifactStore.EnsureWorkflowWriteAllowed(
            workflowArtifactPlanId,
            workflowArtifactNodeId,
            destinationPath,
            allowOutputRoot: true,
            argumentPath: "destination");
        _workspaceGuard.EnsurePathDoesNotTargetWorkspaceRoot(destinationPath);

        if (workspace.TryGetEntry(destinationRelativePath, out var destinationEntry)
            && destinationEntry!.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.File)
        {
            throw new ToolUsageException("archive_destination_unavailable", ToolExecutionFailureKind.Conflict, "The destination path already exists as a file.", "destination", "Choose another destination path.");
        }

        if (destinationEntry is null) workspace.CreateDirectory(destinationRelativePath);

        var entriesExtracted = 0;
        long bytesWritten = 0;
        var skipped = 0;
        var skippedLinks = 0;

        void EnsureLimits()
        {
            if (entriesExtracted >= maxEntries)
            {
                throw new ToolUsageException("archive_entry_limit_exceeded", ToolExecutionFailureKind.UnsupportedOperation, $"Archive contains more than the allowed {maxEntries} entries.", "maxEntries");
            }
            if (bytesWritten > maxBytes)
            {
                throw new ToolUsageException("archive_size_limit_exceeded", ToolExecutionFailureKind.UnsupportedOperation, $"Archive exceeds the allowed {maxBytes} uncompressed bytes.", "maxBytes");
            }
        }

        string ResolveEntryTarget(string entryKey)
        {
            if (string.IsNullOrWhiteSpace(entryKey))
            {
                throw UnsafeArchive();
            }

            var normalized = entryKey.Replace('\\', '/');
            if (normalized.StartsWith("/", StringComparison.Ordinal))
            {
                throw UnsafeArchive();
            }
            while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
            normalized = normalized.TrimEnd('/');
            if (normalized.Length == 0)
            {
                throw UnsafeArchive();
            }

            string combined;
            try
            {
                combined = workspace.NormalizeRelativePath($"{destinationRelativePath}/{normalized}".TrimStart('/'));
            }
            catch (OpenParrot.Shared.Filesystem.RootedFileSystemException) { throw UnsafeArchive(); }

            return combined;
        }

        using (var archiveStream = workspace.OpenRead(archiveRelativePath))
        {
            if (string.Equals(format, "7z", StringComparison.Ordinal))
            {
                using var archive = ArchiveFactory.OpenArchive(archiveStream);
                foreach (var entry in archive.Entries)
                {
                    if (IsArchiveMetadataEntry(entry.Key)) continue;
                    if (entry.IsDirectory)
                    {
                        var directoryTarget = ResolveEntryTarget(entry.Key ?? string.Empty);
                        workspace.CreateDirectory(directoryTarget);
                        continue;
                    }

                    if (entry.LinkTarget is not null)
                    {
                        skippedLinks++;
                        continue;
                    }

                    entriesExtracted++;
                    EnsureLimits();

                    var target = ResolveEntryTarget(entry.Key ?? string.Empty);
                    if (workspace.TryGetEntry(target, out _) && !overwrite)
                    {
                        skipped++;
                        continue;
                    }

                    using var entryStream = entry.OpenEntryStream();
                    WriteEntryStreamToFile(workspace, entryStream, target, overwrite, ref bytesWritten, maxBytes);
                }
            }
            else
            {
                using var reader = ReaderFactory.OpenReader(archiveStream);
                while (reader.MoveToNextEntry())
                {
                    var entry = reader.Entry;
                    if (entry is null)
                    {
                        continue;
                    }
                    if (IsArchiveMetadataEntry(entry.Key)) continue;

                    if (entry.IsDirectory)
                    {
                        var directoryTarget = ResolveEntryTarget(entry.Key ?? string.Empty);
                        workspace.CreateDirectory(directoryTarget);
                        continue;
                    }

                    if (entry.LinkTarget is not null)
                    {
                        skippedLinks++;
                        continue;
                    }

                    entriesExtracted++;
                    EnsureLimits();

                    var target = ResolveEntryTarget(entry.Key ?? string.Empty);
                    if (workspace.TryGetEntry(target, out _) && !overwrite)
                    {
                        skipped++;
                        continue;
                    }

                    using var entryStream = reader.OpenEntryStream();
                    WriteEntryStreamToFile(workspace, entryStream, target, overwrite, ref bytesWritten, maxBytes);
                }
            }
        }

        return JsonSerializer.Serialize(new
        {
            archivePath,
            destination = destinationPath,
            format,
            entriesExtracted,
            bytesWritten,
            skipped,
            skippedLinks,
            overwrite
        });
    }

    private static void WriteEntryStreamToFile(OpenParrot.Shared.Filesystem.IRootedFileSystemSession workspace, Stream entryStream, string target, bool overwrite, ref long bytesWritten, long maxBytes)
    {
        var total = bytesWritten;
        workspace.WriteFile(target, overwrite, output =>
        {
            var buffer = new byte[81920];
            int read;
            while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    throw new ToolUsageException("archive_size_limit_exceeded", ToolExecutionFailureKind.UnsupportedOperation, $"Archive exceeds the allowed {maxBytes} uncompressed bytes.", "maxBytes");
                }
                output.Write(buffer, 0, read);
            }
        });
        bytesWritten = total;
    }

    private static bool IsArchiveMetadataEntry(string? key)
    {
        var normalized = (key ?? string.Empty).Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        var firstSegment = normalized.Split('/', 2)[0];
        return firstSegment.StartsWith("PaxHeaders.", StringComparison.Ordinal)
            || string.Equals(normalized, "@LongLink", StringComparison.Ordinal);
    }

    private static ToolTerminalException UnsafeArchive() => new(
        "unsafe_archive_entry",
        ToolExecutionFailureKind.PolicyDenied,
        "The archive contains an unsafe entry and cannot be extracted.");
}
