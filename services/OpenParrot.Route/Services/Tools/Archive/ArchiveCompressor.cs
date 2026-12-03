using System.IO.Compression;
using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Workspace;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;
using SharpCompress.Common;
using SharpCompress.Common.Options;
using SharpCompress.Compressors;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;
using SharpCompress.Writers.Tar;
using SharpCompress.Writers.Zip;

namespace OpenParrot.Route.Services.Tools.Archive;

/// <summary>
/// Owns creation of ZIP / TAR / TAR.GZ / GZ / BZ2 / 7Z archives from a set of
/// workspace file/directory sources. Replaces the
/// <c>ExecuteFileCompressAsync / ResolveCompressionFormat / WriteCompressedArchiveAsync</c>
/// set previously embedded in <c>ToolExecutor</c>.
/// </summary>
public interface IArchiveCompressor
{
    Task<string> CompressAsync(
        string agentId,
        string argumentsJson,
        string? workflowArtifactPlanId,
        string? workflowArtifactNodeId,
        CancellationToken cancellationToken);
}

public sealed class ArchiveCompressor : IArchiveCompressor
{
    private readonly IConfiguration _config;
    private readonly IWorkspacePathGuard _workspaceGuard;
    private readonly IWorkflowArtifactStore _artifactStore;

    public ArchiveCompressor(IConfiguration config, IWorkspacePathGuard workspaceGuard, IWorkflowArtifactStore artifactStore)
    {
        _config = config;
        _workspaceGuard = workspaceGuard;
        _artifactStore = artifactStore;
    }

    public async Task<string> CompressAsync(
        string agentId,
        string argumentsJson,
        string? workflowArtifactPlanId,
        string? workflowArtifactNodeId,
        CancellationToken cancellationToken)
    {
        using var document = JsonArgs.Parse(argumentsJson);
        var root = document.RootElement;

        if (!root.TryGetProperty("sources", out var sourcesElement) || sourcesElement.ValueKind != JsonValueKind.Array)
        {
            throw InvalidArchiveArgument("sources_invalid", "The 'sources' argument must be a non-empty array of workspace paths.", "sources");
        }

        var requestedSources = new List<string>();
        foreach (var element in sourcesElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                throw InvalidArchiveArgument("source_type_invalid", "Each 'sources' entry must be a string.", "sources[]");
            }
            var value = element.GetString();
            if (string.IsNullOrWhiteSpace(value))
            {
                throw InvalidArchiveArgument("source_blank", "Each 'sources' entry must be a non-empty string.", "sources[]");
            }
            requestedSources.Add(value);
        }

        if (requestedSources.Count == 0)
        {
            throw InvalidArchiveArgument("sources_empty", "The 'sources' array must contain at least one entry.", "sources");
        }

        var requestedDestination = root.GetProperty("destination").GetString();
        if (string.IsNullOrWhiteSpace(requestedDestination))
        {
            throw InvalidArchiveArgument("destination_blank", "The 'destination' argument must not be empty.", "destination");
        }

        var format = ResolveCompressionFormat(root, requestedDestination);
        var overwrite = root.TryGetProperty("overwrite", out var overwriteProp)
            && overwriteProp.ValueKind == JsonValueKind.True;

        _workspaceGuard.EnsureWritableWorkspacePath(agentId, requestedDestination);
        var destinationPath = _workspaceGuard.ResolveWorkspacePath(requestedDestination);
        var destinationRelativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requestedDestination);
        _artifactStore.EnsureWorkflowWriteAllowed(
            workflowArtifactPlanId,
            workflowArtifactNodeId,
            destinationPath,
            argumentPath: "destination");
        _workspaceGuard.EnsurePathDoesNotTargetWorkspaceRoot(destinationPath);

        using var workspace = _workspaceGuard.OpenWorkspace();
        var resolvedSources = new List<(string Requested, string FullPath, string RelativePath, bool IsDirectory)>();
        var readDenied = false;
        foreach (var requested in requestedSources)
        {
            var fullPath = _workspaceGuard.ResolveWorkspacePath(requested);
            var relativePath = _workspaceGuard.ResolveWorkspaceRelativePath(requested, allowRoot: true);
            try
            {
                _artifactStore.EnsureWorkflowReadAllowed(workflowArtifactPlanId, workflowArtifactNodeId, fullPath);
            }
            catch (WorkflowArtifactReadDeniedException)
            {
                readDenied = true;
                continue;
            }

            resolvedSources.Add((requested, fullPath, relativePath, IsDirectory: false));
        }

        if (readDenied)
        {
            return WorkflowReadDeniedResult.Serialize(new Dictionary<string, object?>
            {
                ["destination"] = requestedDestination,
                ["format"] = format,
                ["entriesWritten"] = 0,
                ["directoriesWritten"] = 0,
                ["sources"] = Array.Empty<string>(),
                ["archiveBytes"] = 0,
                ["overwrite"] = overwrite
            }, mutationApplied: false);
        }

        for (var index = 0; index < resolvedSources.Count; index++)
        {
            var (requested, fullPath, relativePath, _) = resolvedSources[index];
            if (!workspace.TryGetEntry(relativePath, out var entry, allowRoot: true))
            {
                throw new ToolUsageException(
                    "archive_source_unavailable",
                    ToolExecutionFailureKind.InvalidResource,
                    "An archive source is unavailable.",
                    argumentPath: "sources[]",
                    recoveryHint: "Use folder_view or file_glob to discover available source paths.");
            }
            resolvedSources[index] = (requested, fullPath, relativePath, entry!.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory);
        }

        if (workspace.TryGetEntry(destinationRelativePath, out var destinationEntry)
            && destinationEntry!.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory)
        {
            throw DestinationConflict("The destination path already exists as a directory.");
        }
        if (destinationEntry?.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.File)
        {
            if (!overwrite)
            {
                throw DestinationConflict("The destination archive already exists. Set overwrite=true to replace it.");
            }
        }

        var entries = new List<ArchiveEntry>();
        foreach (var (_, _, relativePath, isDirectory) in resolvedSources)
        {
            if (isDirectory)
            {
                var baseName = Path.GetFileName(relativePath);
                if (string.IsNullOrEmpty(baseName))
                {
                    baseName = "root";
                }
                CollectDirectoryEntries(workspace, relativePath, baseName, entries);
            }
            else
            {
                entries.Add(new ArchiveEntry(Path.GetFileName(relativePath), relativePath, false));
            }
        }

        var bytesWritten = await WriteCompressedArchiveAsync(
            workspace,
            format,
            destinationRelativePath,
            overwrite,
            entries,
            cancellationToken);

        var fileCount = entries.Count(entry => !entry.IsDirectory);
        var directoryCount = entries.Count(entry => entry.IsDirectory);

        return JsonSerializer.Serialize(new
        {
            destination = destinationPath,
            format,
            entriesWritten = fileCount,
            directoriesWritten = directoryCount,
            sources = resolvedSources.Select(source => source.FullPath).ToArray(),
            archiveBytes = bytesWritten,
            overwrite
        });
    }

    private static string ResolveCompressionFormat(JsonElement root, string destinationRequested)
    {
        string? explicitFormat = null;
        if (root.TryGetProperty("format", out var formatProp)
            && formatProp.ValueKind == JsonValueKind.String)
        {
            explicitFormat = formatProp.GetString();
        }

        if (!string.IsNullOrWhiteSpace(explicitFormat))
        {
            return NormalizeCompressionFormat(explicitFormat!);
        }

        var inferred = TryInferCompressionFormatFromPath(destinationRequested);
        return inferred ?? "zip";
    }

    private static string NormalizeCompressionFormat(string format)
    {
        var normalized = format.Trim().ToLowerInvariant();
        return normalized switch
        {
            "zip" => "zip",
            "tar" => "tar",
            "tar.gz" or "tgz" => "tar.gz",
            "gz" or "gzip" => "gz",
            "bz2" or "bzip2" => "bz2",
            "7z" or "sevenzip" => "7z",
            "rar" => throw UnsupportedFormat("RAR creation is not supported."),
            _ => throw UnsupportedFormat("The requested compression format is unsupported. Supported formats are zip, tar, tar.gz, tgz, gz, bz2, and 7z.")
        };
    }

    private static string? TryInferCompressionFormatFromPath(string path)
    {
        var fileName = Path.GetFileName(path);
        if (fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            return "tar.gz";
        }

        var extension = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        return extension switch
        {
            "zip" => "zip",
            "tar" => "tar",
            "gz" => "gz",
            "bz2" => "bz2",
            "7z" => "7z",
            _ => null
        };
    }

    private static void CollectDirectoryEntries(OpenParrot.Shared.Filesystem.IRootedFileSystemSession workspace, string rootPath, string archiveBaseName, List<ArchiveEntry> entries)
    {
        entries.Add(new ArchiveEntry(archiveBaseName, rootPath, true));
        foreach (var entry in workspace.Enumerate(rootPath, recursive: true).OrderBy(entry => entry.RelativePath, StringComparer.Ordinal))
        {
            var relative = entry.RelativePath[(rootPath.Length + 1)..];
            entries.Add(new ArchiveEntry($"{archiveBaseName}/{relative}", entry.RelativePath, entry.Kind == OpenParrot.Shared.Filesystem.RootedEntryKind.Directory));
        }
    }

    private static async Task<long> WriteCompressedArchiveAsync(
        OpenParrot.Shared.Filesystem.IRootedFileSystemSession workspace,
        string format,
        string destinationPath,
        bool overwrite,
        IReadOnlyList<ArchiveEntry> entries,
        CancellationToken cancellationToken)
    {
        await workspace.WriteFileAsync(destinationPath, overwrite, async (output, token) =>
        {
            switch (format)
            {
              case "zip":
                WriteMultiEntryArchive(workspace, output,
                    ArchiveType.Zip,
                    new ZipWriterOptions(CompressionType.Deflate),
                    entries);
                break;
            case "tar":
                WriteMultiEntryArchive(workspace, output,
                    ArchiveType.Tar,
                    new TarWriterOptions(CompressionType.None, finalizeArchiveOnClose: true),
                    entries);
                break;
            case "tar.gz":
                WriteMultiEntryArchive(workspace, output,
                    ArchiveType.Tar,
                    new TarWriterOptions(CompressionType.GZip, finalizeArchiveOnClose: true),
                    entries);
                break;
            case "7z":
                WriteMultiEntryArchive(workspace, output,
                    ArchiveType.SevenZip,
                    new SevenZipWriterOptions(CompressionType.LZMA2),
                    entries);
                break;
            case "gz":
                WriteSingleFileGzip(workspace, output, entries);
                break;
            case "bz2":
                await WriteSingleFileBzip2Async(workspace, output, entries, token);
                break;
            default:
                throw UnsupportedFormat("The requested compression format is unsupported.");
            }
        }, cancellationToken);
        return workspace.GetEntry(destinationPath).Length ?? 0;
    }

    private static void WriteMultiEntryArchive(
        OpenParrot.Shared.Filesystem.IRootedFileSystemSession workspace,
        Stream output,
        ArchiveType archiveType,
        IWriterOptions options,
        IReadOnlyList<ArchiveEntry> entries)
    {
        using var writer = WriterFactory.OpenWriter(output, archiveType, options);
        foreach (var (archiveKey, fullPath, isDirectory) in entries)
        {
            if (isDirectory)
            {
                continue;
            }

            using var source = workspace.OpenRead(fullPath);
            writer.Write(archiveKey, source, workspace.GetEntry(fullPath).LastWriteTimeUtc.UtcDateTime);
        }
    }

    private static void WriteSingleFileGzip(
        OpenParrot.Shared.Filesystem.IRootedFileSystemSession workspace,
        Stream output,
        IReadOnlyList<ArchiveEntry> entries)
    {
        var entry = EnsureSingleSourceFile(entries, useBzip2: false);
        using var compressor = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
        using var source = workspace.OpenRead(entry.FullPath);
        source.CopyTo(compressor);
    }

    private static async Task WriteSingleFileBzip2Async(
        OpenParrot.Shared.Filesystem.IRootedFileSystemSession workspace,
        Stream output,
        IReadOnlyList<ArchiveEntry> entries,
        CancellationToken cancellationToken)
    {
        var entry = EnsureSingleSourceFile(entries, useBzip2: true);
        try
        {
            var compressor = await SharpCompress.Compressors.BZip2.BZip2Stream.CreateAsync(
                output,
                SharpCompress.Compressors.CompressionMode.Compress,
                decompressConcatenated: false,
                leaveOpen: true,
                false,
                cancellationToken);
            try
            {
                using var source = workspace.OpenRead(entry.FullPath);
                await source.CopyToAsync(compressor, cancellationToken);
            }
            finally
            {
                await compressor.DisposeAsync();
            }
        }
        catch
        {
            throw;
        }
    }

    private static ArchiveEntry EnsureSingleSourceFile(
        IReadOnlyList<ArchiveEntry> entries,
        bool useBzip2)
    {
        var fileEntries = entries.Where(entry => !entry.IsDirectory).ToArray();
        if (fileEntries.Length != 1)
        {
            throw new ToolUsageException(
                "single_source_required",
                ToolExecutionFailureKind.UnsupportedOperation,
                useBzip2
                    ? "The bz2 format supports only a single source file. Use 'tar.gz' or 'zip' for multiple files or folders."
                    : "The gz format supports only a single source file. Use 'tar.gz' for multiple files or folders.",
                argumentPath: "sources");
        }

        return fileEntries[0];
    }

    private static ToolUsageException InvalidArchiveArgument(string code, string message, string argumentPath) => new(
        code,
        ToolExecutionFailureKind.InvalidArguments,
        message,
        argumentPath,
        "Retry with valid file_compress arguments.");

    private static ToolUsageException DestinationConflict(string message) => new(
        "archive_destination_unavailable",
        ToolExecutionFailureKind.Conflict,
        message,
        argumentPath: "destination",
        recoveryHint: "Choose another destination or set overwrite=true when replacing an existing archive is intended.");

    private static ToolUsageException UnsupportedFormat(string message) => new(
        "compression_format_unsupported",
        ToolExecutionFailureKind.UnsupportedOperation,
        message,
        argumentPath: "format",
        recoveryHint: "Choose zip, tar, tar.gz, tgz, gz, bz2, or 7z.");
}
