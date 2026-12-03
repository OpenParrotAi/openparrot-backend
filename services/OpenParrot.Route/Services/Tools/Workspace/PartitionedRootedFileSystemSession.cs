using OpenParrot.Shared.Filesystem;

namespace OpenParrot.Route.Services.Tools.Workspace;

internal sealed class PartitionedRootedFileSystemSession(
    IRootedFileSystemSession root,
    IReadOnlyList<(string RelativePath, IRootedFileSystemSession Session)> partitions) : IRootedFileSystemSession
{
    private readonly IReadOnlyList<Partition> _partitions = partitions
        .Select(static partition => new Partition(partition.RelativePath, partition.Session))
        .OrderByDescending(static partition => partition.RelativePath.Length)
        .ToArray();
    private bool _disposed;

    public string NormalizeRelativePath(string? path, bool allowRoot = false)
        => root.NormalizeRelativePath(path, allowRoot);

    public RootedEntry GetEntry(string? relativePath, bool allowRoot = false)
    {
        var target = Resolve(relativePath, allowRoot);
        var entry = target.InnerPath.Length == 0
            ? target.Session.GetEntry(null, allowRoot: true)
            : target.Session.GetEntry(target.InnerPath);
        return MapEntry(target.PartitionPath, entry);
    }

    public bool TryGetEntry(string? relativePath, out RootedEntry? entry, bool allowRoot = false)
    {
        try
        {
            entry = GetEntry(relativePath, allowRoot);
            return true;
        }
        catch (RootedFileSystemException ex) when (ex.Failure == RootedFileSystemFailure.NotFound)
        {
            entry = null;
            return false;
        }
    }

    public IReadOnlyList<RootedEntry> Enumerate(string? relativeDirectory = null, bool recursive = false, bool rejectUnsafeEntries = false)
    {
        var target = Resolve(relativeDirectory ?? string.Empty, allowRoot: true);
        var entries = target.Session
            .Enumerate(target.InnerPath.Length == 0 ? null : target.InnerPath, recursive, rejectUnsafeEntries)
            .Select(entry => MapEntry(target.PartitionPath, entry))
            .ToDictionary(static entry => entry.RelativePath, StringComparer.Ordinal);
        if (target.PartitionPath.Length == 0)
        {
            foreach (var partition in _partitions.Where(partition =>
                         ParentPath(partition.RelativePath) == target.InnerPath
                         || (recursive && IsInside(partition.RelativePath, target.InnerPath))))
            {
                var partitionRoot = MapEntry(
                    partition.RelativePath,
                    partition.Session.GetEntry(null, allowRoot: true));
                entries[partitionRoot.RelativePath] = partitionRoot;
                if (!recursive) continue;
                foreach (var entry in partition.Session.Enumerate(recursive: true))
                {
                    var mapped = MapEntry(partition.RelativePath, entry);
                    entries[mapped.RelativePath] = mapped;
                }
            }
        }
        return entries.Values.OrderBy(static entry => entry.RelativePath, StringComparer.Ordinal).ToArray();
    }

    public Stream OpenRead(string relativePath)
        => OpenRead(relativePath, out _);

    public Stream OpenRead(string relativePath, out RootedEntry metadata)
    {
        var target = Resolve(relativePath);
        var stream = target.Session.OpenRead(target.InnerPath, out var innerMetadata);
        metadata = MapEntry(target.PartitionPath, innerMetadata);
        return stream;
    }

    public string ReadAllText(string relativePath)
    {
        var target = Resolve(relativePath);
        return target.Session.ReadAllText(target.InnerPath);
    }

    public Task<string> ReadAllTextAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var target = Resolve(relativePath);
        return target.Session.ReadAllTextAsync(target.InnerPath, cancellationToken);
    }

    public byte[] ReadAllBytes(string relativePath)
    {
        var target = Resolve(relativePath);
        return target.Session.ReadAllBytes(target.InnerPath);
    }

    public Task<byte[]> ReadAllBytesAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var target = Resolve(relativePath);
        return target.Session.ReadAllBytesAsync(target.InnerPath, cancellationToken);
    }

    public void WriteAllText(string relativePath, string content, bool overwrite, System.Text.Encoding? encoding = null)
    {
        var target = Resolve(relativePath);
        target.Session.WriteAllText(target.InnerPath, content, overwrite, encoding);
    }

    public Task WriteAllTextAsync(string relativePath, string content, bool overwrite, System.Text.Encoding? encoding = null, CancellationToken cancellationToken = default)
    {
        var target = Resolve(relativePath);
        return target.Session.WriteAllTextAsync(target.InnerPath, content, overwrite, encoding, cancellationToken);
    }

    public void AppendAllText(string relativePath, string content, bool prepend = false, System.Text.Encoding? encoding = null)
    {
        var target = Resolve(relativePath);
        target.Session.AppendAllText(target.InnerPath, content, prepend, encoding);
    }

    public Task AppendAllTextAsync(string relativePath, string content, bool prepend = false, System.Text.Encoding? encoding = null, CancellationToken cancellationToken = default)
    {
        var target = Resolve(relativePath);
        return target.Session.AppendAllTextAsync(target.InnerPath, content, prepend, encoding, cancellationToken);
    }

    public void WriteFile(string relativePath, bool overwrite, Action<Stream> writer)
    {
        var target = Resolve(relativePath);
        target.Session.WriteFile(target.InnerPath, overwrite, writer);
    }

    public Task WriteFileAsync(string relativePath, bool overwrite, Func<Stream, CancellationToken, Task> writer, CancellationToken cancellationToken = default)
    {
        var target = Resolve(relativePath);
        return target.Session.WriteFileAsync(target.InnerPath, overwrite, writer, cancellationToken);
    }

    public void CreateDirectory(string relativePath, bool recursive = true)
    {
        var target = Resolve(relativePath);
        if (target.InnerPath.Length == 0)
        {
            var entry = target.Session.GetEntry(null, allowRoot: true);
            if (entry.Kind != RootedEntryKind.Directory)
            {
                throw PolicyDenied("The configured workspace partition is not a directory.");
            }
            return;
        }
        target.Session.CreateDirectory(target.InnerPath, recursive);
    }

    public void Move(string sourceRelativePath, string destinationRelativePath, bool overwrite = false)
    {
        var source = Resolve(sourceRelativePath);
        var destination = Resolve(destinationRelativePath);
        if (!string.Equals(source.PartitionPath, destination.PartitionPath, StringComparison.Ordinal))
        {
            throw PolicyDenied("Filesystem entries cannot be moved across workspace partitions.");
        }
        if (source.InnerPath.Length == 0 || destination.InnerPath.Length == 0)
        {
            throw PolicyDenied("A workspace partition root cannot be moved or replaced.");
        }
        source.Session.Move(source.InnerPath, destination.InnerPath, overwrite);
    }

    public void Delete(string relativePath, bool recursive = false)
    {
        var target = Resolve(relativePath);
        if (target.InnerPath.Length == 0 && target.PartitionPath.Length > 0)
        {
            throw PolicyDenied("A workspace partition root cannot be deleted.");
        }
        target.Session.Delete(target.InnerPath, recursive);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var partition in _partitions)
        {
            partition.Session.Dispose();
        }
        root.Dispose();
    }

    private Target Resolve(string? path, bool allowRoot = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var relative = root.NormalizeRelativePath(path, allowRoot);
        foreach (var partition in _partitions)
        {
            if (string.Equals(relative, partition.RelativePath, StringComparison.Ordinal))
            {
                return new Target(partition.RelativePath, string.Empty, partition.Session);
            }
            if (relative.StartsWith(partition.RelativePath + '/', StringComparison.Ordinal))
            {
                return new Target(
                    partition.RelativePath,
                    relative[(partition.RelativePath.Length + 1)..],
                    partition.Session);
            }
        }
        return new Target(string.Empty, relative, root);
    }

    private static RootedEntry MapEntry(string partitionPath, RootedEntry entry)
    {
        if (partitionPath.Length == 0) return entry;
        if (entry.RelativePath.Length > 0)
        {
            return entry with { RelativePath = $"{partitionPath}/{entry.RelativePath}" };
        }
        return entry with
        {
            RelativePath = partitionPath,
            Name = partitionPath[(partitionPath.LastIndexOf('/') + 1)..]
        };
    }

    private static RootedFileSystemException PolicyDenied(string message)
        => new(RootedFileSystemFailure.PolicyDenied, message);

    private static string ParentPath(string path)
    {
        var separator = path.LastIndexOf('/');
        return separator < 0 ? string.Empty : path[..separator];
    }

    private static bool IsInside(string path, string directory)
        => directory.Length == 0 || path.StartsWith(directory + '/', StringComparison.Ordinal);

    private sealed record Partition(string RelativePath, IRootedFileSystemSession Session);
    private sealed record Target(string PartitionPath, string InnerPath, IRootedFileSystemSession Session);
}
