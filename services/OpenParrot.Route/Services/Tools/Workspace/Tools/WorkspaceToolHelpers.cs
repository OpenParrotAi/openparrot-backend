using System.Text.Json;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Filesystem;

namespace OpenParrot.Route.Services.Tools.Workspace.Tools;

/// <summary>
/// Shared helpers for the workspace file/folder tools. Kept internal so the
/// executor never needs to know about them.
/// </summary>
internal static class WorkspaceToolHelpers
{
    public static string SerializeDirectoryListing(IRootedFileSystemSession workspace, string relativePath, string path, string? requestedPath, string? note)
    {
        var entries = workspace.Enumerate(relativePath)
            .Select(entry => new
            {
                name = entry.Name,
                path = entry.RelativePath,
                type = entry.Kind == RootedEntryKind.Directory ? "directory" : "file"
            })
            .OrderBy(entry => entry.name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            path,
            requestedPath,
            entryType = "directory",
            entries,
            count = entries.Length,
            note
        });
    }
}
