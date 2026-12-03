using OpenParrot.Route.Services.Tools.Contracts;

namespace OpenParrot.Route.Services.Tools.Archive;

/// <summary>
/// Pure mapping helpers shared by the extractor and compressor: turning a
/// filename / extension into the canonical archive format string.
/// </summary>
public static class ArchiveFormatDetector
{
    public static string DetectFromPath(string archivePath)
    {
        var fileName = Path.GetFileName(archivePath);
        if (fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            return "tar.gz";
        }
        if (fileName.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".tbz2", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".tbz", StringComparison.OrdinalIgnoreCase))
        {
            return "tar.bz2";
        }

        var extension = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        return extension switch
        {
            "zip" => "zip",
            "rar" => "rar",
            "7z" => "7z",
            "tar" => "tar",
            "gz" => "gzip",
            "bz2" => "bzip2",
            _ => throw new ToolUsageException(
                "archive_format_unsupported",
                ToolExecutionFailureKind.UnsupportedOperation,
                "The archive extension is unsupported. Supported extensions are .zip, .rar, .tar, .gz, .bz2, .tar.gz, .tgz, and .7z.",
                argumentPath: "path",
                recoveryHint: "Choose a supported archive file.")
        };
    }
}
