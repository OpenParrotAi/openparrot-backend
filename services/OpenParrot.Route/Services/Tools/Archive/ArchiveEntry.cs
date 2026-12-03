namespace OpenParrot.Route.Services.Tools.Archive;

/// <summary>
/// One entry in an archive — either a file payload to be written or a directory
/// marker that the archive writer should emit before any children.
/// </summary>
public sealed record ArchiveEntry(string ArchiveKey, string FullPath, bool IsDirectory);
