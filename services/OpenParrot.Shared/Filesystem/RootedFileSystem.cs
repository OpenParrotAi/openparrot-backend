using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenParrot.Shared.Filesystem;

public enum RootedFileSystemFailure
{
    InvalidPath,
    PolicyDenied,
    NotFound,
    Conflict,
    UnsupportedPlatform,
    IoError
}

public sealed class RootedFileSystemException(
    RootedFileSystemFailure failure,
    string message,
    Exception? innerException = null) : IOException(message, innerException)
{
    public RootedFileSystemFailure Failure { get; } = failure;
}

public enum RootedEntryKind
{
    File,
    Directory
}

public sealed record RootedEntry(
    string RelativePath,
    string Name,
    RootedEntryKind Kind,
    long? Length,
    DateTimeOffset LastWriteTimeUtc);

public interface IRootedFileSystem
{
    IRootedFileSystemSession OpenRoot(string absoluteRoot);
}

public interface IRootedFileSystemSession : IDisposable
{
    string NormalizeRelativePath(string? path, bool allowRoot = false);
    RootedEntry GetEntry(string? relativePath, bool allowRoot = false);
    bool TryGetEntry(string? relativePath, out RootedEntry? entry, bool allowRoot = false);
    IReadOnlyList<RootedEntry> Enumerate(string? relativeDirectory = null, bool recursive = false, bool rejectUnsafeEntries = false);
    Stream OpenRead(string relativePath);
    Stream OpenRead(string relativePath, out RootedEntry metadata);
    string ReadAllText(string relativePath);
    Task<string> ReadAllTextAsync(string relativePath, CancellationToken cancellationToken = default);
    byte[] ReadAllBytes(string relativePath);
    Task<byte[]> ReadAllBytesAsync(string relativePath, CancellationToken cancellationToken = default);
    void WriteAllText(string relativePath, string content, bool overwrite, System.Text.Encoding? encoding = null);
    Task WriteAllTextAsync(string relativePath, string content, bool overwrite, System.Text.Encoding? encoding = null, CancellationToken cancellationToken = default);
    void AppendAllText(string relativePath, string content, bool prepend = false, System.Text.Encoding? encoding = null);
    Task AppendAllTextAsync(string relativePath, string content, bool prepend = false, System.Text.Encoding? encoding = null, CancellationToken cancellationToken = default);
    void WriteFile(string relativePath, bool overwrite, Action<Stream> writer);
    Task WriteFileAsync(string relativePath, bool overwrite, Func<Stream, CancellationToken, Task> writer, CancellationToken cancellationToken = default);
    void CreateDirectory(string relativePath, bool recursive = true);
    void Move(string sourceRelativePath, string destinationRelativePath, bool overwrite = false);
    void Delete(string relativePath, bool recursive = false);
}

/// <summary>
/// Provides descriptor-relative access to an untrusted tree. Linux requires
/// openat2(2); macOS uses a component walk with openat(2) and O_NOFOLLOW.
/// There is intentionally no path-based or Windows fallback.
/// </summary>
public sealed class RootedFileSystem : IRootedFileSystem
{
    public IRootedFileSystemSession OpenRoot(string absoluteRoot)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new RootedFileSystemException(
                RootedFileSystemFailure.UnsupportedPlatform,
                "Secure rooted filesystem access is unavailable on this platform.");
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            throw new RootedFileSystemException(
                RootedFileSystemFailure.UnsupportedPlatform,
                "Secure rooted filesystem access is unavailable on this platform.");
        }

        if (string.IsNullOrWhiteSpace(absoluteRoot) || !Path.IsPathFullyQualified(absoluteRoot))
        {
            throw new RootedFileSystemException(RootedFileSystemFailure.InvalidPath, "The filesystem root must be an absolute path.");
        }

        var flags = NativeFlags.ReadOnly | NativeFlags.Directory | NativeFlags.NoFollow | NativeFlags.CloseOnExec;
        var fd = Native.open(absoluteRoot, flags, 0);
        if (fd < 0)
        {
            throw NativeFailure("The filesystem root is unavailable.", Marshal.GetLastPInvokeError());
        }

        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            var rootStat = Native.ReadStat(fd);
            if (!rootStat.IsDirectory)
            {
                throw new RootedFileSystemException(RootedFileSystemFailure.PolicyDenied, "The filesystem root is not a directory.");
            }

            if (OperatingSystem.IsLinux())
            {
                using var probe = Native.OpenAt2(fd, ".", NativeFlags.ReadOnly | NativeFlags.Directory | NativeFlags.CloseOnExec);
            }

            return new UnixRootedFileSystemSession(handle, rootStat.Device);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static RootedFileSystemException NativeFailure(string message, int error)
    {
        // Linux and Darwin share these errno values for the cases relevant here.
        var failure = error switch
        {
            2 or 20 => RootedFileSystemFailure.NotFound, // ENOENT / ENOTDIR
            17 or 39 or 66 => RootedFileSystemFailure.Conflict, // EEXIST / ENOTEMPTY variants
            18 or 40 or 62 => RootedFileSystemFailure.PolicyDenied, // EXDEV / ELOOP variants
            38 => RootedFileSystemFailure.UnsupportedPlatform, // ENOSYS
            13 or 1 => RootedFileSystemFailure.PolicyDenied, // EACCES / EPERM
            _ => RootedFileSystemFailure.IoError
        };
        return new RootedFileSystemException(failure, message);
    }
}

internal sealed class UnixRootedFileSystemSession(SafeFileHandle rootHandle, ulong rootDevice) : IRootedFileSystemSession
{
    private readonly SafeFileHandle _rootHandle = rootHandle;
    private readonly ulong _rootDevice = rootDevice;
    private bool _disposed;

    public string NormalizeRelativePath(string? path, bool allowRoot = false)
    {
        if (path is null)
        {
            if (allowRoot) return string.Empty;
            throw InvalidPath();
        }

        var normalized = path.Trim().Replace('\\', '/');
        if (normalized.Length == 0 || normalized == ".")
        {
            if (allowRoot) return string.Empty;
            throw InvalidPath();
        }

        if (normalized[0] == '/' || normalized.Contains('\0')
            || (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':'))
        {
            throw InvalidPath();
        }

        var segments = normalized.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
        {
            throw InvalidPath();
        }

        return string.Join('/', segments);
    }

    public RootedEntry GetEntry(string? relativePath, bool allowRoot = false)
    {
        var relative = NormalizeRelativePath(relativePath, allowRoot);
        using var handle = relative.Length == 0 ? DuplicateRoot() : OpenAny(relative);
        return CreateEntry(relative, handle);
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
        var relative = NormalizeRelativePath(relativeDirectory ?? string.Empty, allowRoot: true);
        using var directory = relative.Length == 0 ? DuplicateRoot() : OpenDirectory(relative);
        var results = new List<RootedEntry>();
        EnumerateCore(directory, relative, recursive, rejectUnsafeEntries, results);
        return results;
    }

    public Stream OpenRead(string relativePath)
        => OpenRead(relativePath, out _);

    public Stream OpenRead(string relativePath, out RootedEntry metadata)
    {
        var relative = NormalizeRelativePath(relativePath);
        var handle = OpenFile(relative, NativeFlags.ReadOnly);
        try
        {
            metadata = CreateEntry(relative, handle);
            if (metadata.Kind != RootedEntryKind.File)
            {
                throw new RootedFileSystemException(RootedFileSystemFailure.PolicyDenied, "The requested file is not a safe regular file.");
            }
            return new FileStream(handle, FileAccess.Read, bufferSize: 81920, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public string ReadAllText(string relativePath)
    {
        using var stream = OpenRead(relativePath);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public async Task<string> ReadAllTextAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        await using var stream = OpenRead(relativePath);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    public byte[] ReadAllBytes(string relativePath)
    {
        using var stream = OpenRead(relativePath);
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    public async Task<byte[]> ReadAllBytesAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        await using var stream = OpenRead(relativePath);
        using var output = new MemoryStream();
        await stream.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        return output.ToArray();
    }

    public void WriteAllText(string relativePath, string content, bool overwrite, System.Text.Encoding? encoding = null)
    {
        encoding ??= new System.Text.UTF8Encoding(false);
        WriteFile(relativePath, overwrite, stream =>
        {
            using var writer = new StreamWriter(stream, encoding, leaveOpen: true);
            writer.Write(content);
            writer.Flush();
        });
    }

    public Task WriteAllTextAsync(string relativePath, string content, bool overwrite, System.Text.Encoding? encoding = null, CancellationToken cancellationToken = default)
    {
        encoding ??= new System.Text.UTF8Encoding(false);
        return WriteFileAsync(relativePath, overwrite, async (stream, token) =>
        {
            await using var writer = new StreamWriter(stream, encoding, leaveOpen: true);
            await writer.WriteAsync(content.AsMemory(), token).ConfigureAwait(false);
            await writer.FlushAsync(token).ConfigureAwait(false);
        }, cancellationToken);
    }

    public void AppendAllText(string relativePath, string content, bool prepend = false, System.Text.Encoding? encoding = null)
    {
        encoding ??= new System.Text.UTF8Encoding(false);
        var existing = TryGetEntry(relativePath, out _) ? ReadAllText(relativePath) : string.Empty;
        WriteAllText(relativePath, prepend ? content + existing : existing + content, overwrite: true, encoding);
    }

    public Task AppendAllTextAsync(string relativePath, string content, bool prepend = false, System.Text.Encoding? encoding = null, CancellationToken cancellationToken = default)
        => AppendCoreAsync(relativePath, content, prepend, encoding, cancellationToken);

    private async Task AppendCoreAsync(string relativePath, string content, bool prepend, System.Text.Encoding? encoding, CancellationToken cancellationToken)
    {
        encoding ??= new System.Text.UTF8Encoding(false);
        var existing = TryGetEntry(relativePath, out _) ? await ReadAllTextAsync(relativePath, cancellationToken).ConfigureAwait(false) : string.Empty;
        await WriteAllTextAsync(relativePath, prepend ? content + existing : existing + content, overwrite: true, encoding, cancellationToken).ConfigureAwait(false);
    }

    public void WriteFile(string relativePath, bool overwrite, Action<Stream> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var relative = NormalizeRelativePath(relativePath);
        var (parentPath, leaf) = SplitParent(relative);
        using var parent = OpenOrCreateDirectory(parentPath);
        var temporary = $".openparrot-{Guid.NewGuid():N}.tmp";
        using var temporaryHandle = OpenAt(parent, temporary,
            NativeFlags.WriteOnly | NativeFlags.Create | NativeFlags.Exclusive | NativeFlags.NoFollow | NativeFlags.CloseOnExec,
            Convert.ToUInt32("600", 8));
        PreserveReplacementPermissions(parent, leaf, temporaryHandle, overwrite);
        var committed = false;
        try
        {
            using (var stream = new FileStream(temporaryHandle, FileAccess.Write, bufferSize: 81920, isAsync: false))
            {
                writer(stream);
                stream.Flush(flushToDisk: true);
            }
            RenameAt(parent, temporary, parent, leaf, overwrite);
            committed = true;
        }
        finally
        {
            if (!committed) TryUnlink(parent, temporary, directory: false);
        }
    }

    public async Task WriteFileAsync(string relativePath, bool overwrite, Func<Stream, CancellationToken, Task> writer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var relative = NormalizeRelativePath(relativePath);
        var (parentPath, leaf) = SplitParent(relative);
        using var parent = OpenOrCreateDirectory(parentPath);
        var temporary = $".openparrot-{Guid.NewGuid():N}.tmp";
        using var temporaryHandle = OpenAt(parent, temporary,
            NativeFlags.WriteOnly | NativeFlags.Create | NativeFlags.Exclusive | NativeFlags.NoFollow | NativeFlags.CloseOnExec,
            Convert.ToUInt32("600", 8));
        PreserveReplacementPermissions(parent, leaf, temporaryHandle, overwrite);
        var committed = false;
        try
        {
            await using (var stream = new FileStream(temporaryHandle, FileAccess.Write, bufferSize: 81920, isAsync: false))
            {
                await writer(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            RenameAt(parent, temporary, parent, leaf, overwrite);
            committed = true;
        }
        finally
        {
            if (!committed) TryUnlink(parent, temporary, directory: false);
        }
    }

    public void CreateDirectory(string relativePath, bool recursive = true)
    {
        var relative = NormalizeRelativePath(relativePath);
        if (recursive)
        {
            using var created = OpenOrCreateDirectory(relative);
            return;
        }

        var (parentPath, leaf) = SplitParent(relative);
        using var parent = OpenDirectoryOrRoot(parentPath);
        if (Native.mkdirat(Fd(parent), leaf, Convert.ToUInt32("700", 8)) != 0)
        {
            throw RootedFileSystem.NativeFailure("The directory could not be created.", Marshal.GetLastPInvokeError());
        }
    }

    public void Move(string sourceRelativePath, string destinationRelativePath, bool overwrite = false)
    {
        var source = NormalizeRelativePath(sourceRelativePath);
        var destination = NormalizeRelativePath(destinationRelativePath);
        var (sourceParentPath, sourceLeaf) = SplitParent(source);
        var (destinationParentPath, destinationLeaf) = SplitParent(destination);
        using var sourceParent = OpenDirectoryOrRoot(sourceParentPath);
        // Keep same-directory renames anchored to one handle. Reopening the named
        // destination with create semantics could recreate a parent concurrently
        // unlinked by an erasure fence before the atomic rename.
        if (string.Equals(sourceParentPath, destinationParentPath, StringComparison.Ordinal))
        {
            RenameAt(sourceParent, sourceLeaf, sourceParent, destinationLeaf, overwrite);
            return;
        }
        using var destinationParent = OpenOrCreateDirectory(destinationParentPath);
        RenameAt(sourceParent, sourceLeaf, destinationParent, destinationLeaf, overwrite);
    }

    public void Delete(string relativePath, bool recursive = false)
    {
        var relative = NormalizeRelativePath(relativePath);
        var (parentPath, leaf) = SplitParent(relative);
        using var parent = OpenDirectoryOrRoot(parentPath);

        SafeFileHandle? directory = null;
        try
        {
            directory = OpenAt(parent, leaf, NativeFlags.ReadOnly | NativeFlags.Directory | NativeFlags.NoFollow | NativeFlags.CloseOnExec);
        }
        catch (RootedFileSystemException ex) when (ex.Failure is RootedFileSystemFailure.NotFound or RootedFileSystemFailure.PolicyDenied)
        {
            if (Native.unlinkat(Fd(parent), leaf, 0) != 0)
            {
                throw RootedFileSystem.NativeFailure("The file could not be deleted.", Marshal.GetLastPInvokeError());
            }
            return;
        }

        using (directory)
        {
            var names = Native.ReadDirectoryNames(Fd(directory));
            if (names.Count > 0 && !recursive)
            {
                throw new RootedFileSystemException(RootedFileSystemFailure.Conflict, "The directory is not empty.");
            }
            if (recursive) DeleteDirectoryContents(directory);
        }

        if (Native.unlinkat(Fd(parent), leaf, NativeFlags.RemoveDirectory) != 0)
        {
            throw RootedFileSystem.NativeFailure("The directory could not be deleted.", Marshal.GetLastPInvokeError());
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _rootHandle.Dispose();
    }

    private void EnumerateCore(
        SafeFileHandle directory,
        string relativeDirectory,
        bool recursive,
        bool rejectUnsafeEntries,
        List<RootedEntry> results)
    {
        foreach (var name in Native.ReadDirectoryNames(Fd(directory)).OrderBy(value => value, StringComparer.Ordinal))
        {
            var relative = relativeDirectory.Length == 0 ? name : $"{relativeDirectory}/{name}";
            SafeFileHandle? child = null;
            try
            {
                child = OpenAt(directory, name, NativeFlags.ReadOnly | NativeFlags.Directory | NativeFlags.NoFollow | NativeFlags.CloseOnExec);
                var entry = CreateEntry(relative, child);
                results.Add(entry);
                if (recursive) EnumerateCore(child, relative, recursive: true, rejectUnsafeEntries, results);
            }
            catch (RootedFileSystemException ex) when (ex.Failure is RootedFileSystemFailure.NotFound or RootedFileSystemFailure.PolicyDenied)
            {
                child?.Dispose();
                child = null;
                try
                {
                    using var file = OpenAt(directory, name, NativeFlags.ReadOnly | NativeFlags.NoFollow | NativeFlags.CloseOnExec);
                    var stat = Native.ReadStat(Fd(file));
                    if (!stat.IsRegularFile || stat.LinkCount > 1)
                    {
                        if (rejectUnsafeEntries)
                        {
                            throw new RootedFileSystemException(
                                RootedFileSystemFailure.PolicyDenied,
                                "The directory contains an unsafe filesystem entry.");
                        }
                        continue;
                    }
                    results.Add(CreateEntry(relative, file));
                }
                catch (RootedFileSystemException denied) when (denied.Failure is RootedFileSystemFailure.NotFound or RootedFileSystemFailure.PolicyDenied)
                {
                    if (rejectUnsafeEntries)
                    {
                        throw new RootedFileSystemException(
                            RootedFileSystemFailure.PolicyDenied,
                            "The directory contains an unsafe or unstable filesystem entry.",
                            denied);
                    }
                    // Entries that change during enumeration, links, devices, and mount
                    // boundaries are deliberately omitted.
                }
            }
            finally
            {
                child?.Dispose();
            }
        }
    }

    private void DeleteDirectoryContents(SafeFileHandle directory)
    {
        foreach (var name in Native.ReadDirectoryNames(Fd(directory)))
        {
            SafeFileHandle? child = null;
            try
            {
                child = OpenAt(directory, name, NativeFlags.ReadOnly | NativeFlags.Directory | NativeFlags.NoFollow | NativeFlags.CloseOnExec);
                DeleteDirectoryContents(child);
                child.Dispose();
                child = null;
                if (Native.unlinkat(Fd(directory), name, NativeFlags.RemoveDirectory) != 0)
                {
                    throw RootedFileSystem.NativeFailure("A directory entry could not be deleted.", Marshal.GetLastPInvokeError());
                }
            }
            catch (RootedFileSystemException ex) when (ex.Failure is RootedFileSystemFailure.NotFound or RootedFileSystemFailure.PolicyDenied)
            {
                child?.Dispose();
                child = null;
                if (Native.unlinkat(Fd(directory), name, 0) != 0 && Marshal.GetLastPInvokeError() != 2)
                {
                    throw RootedFileSystem.NativeFailure("A file entry could not be deleted.", Marshal.GetLastPInvokeError());
                }
            }
            finally
            {
                child?.Dispose();
            }
        }
    }

    private RootedEntry CreateEntry(string relative, SafeFileHandle handle)
    {
        var stat = Native.ReadStat(Fd(handle));
        if (stat.Device != _rootDevice)
        {
            throw new RootedFileSystemException(RootedFileSystemFailure.PolicyDenied, "The requested path crosses a filesystem boundary.");
        }
        if (!stat.IsDirectory && !stat.IsRegularFile)
        {
            throw new RootedFileSystemException(RootedFileSystemFailure.PolicyDenied, "The requested path is not a safe filesystem entry.");
        }
        if (stat.IsRegularFile && stat.LinkCount > 1)
        {
            throw new RootedFileSystemException(RootedFileSystemFailure.PolicyDenied, "Multiply linked files are not accessible.");
        }

        var name = relative.Length == 0 ? string.Empty : relative[(relative.LastIndexOf('/') + 1)..];
        return new RootedEntry(
            relative,
            name,
            stat.IsDirectory ? RootedEntryKind.Directory : RootedEntryKind.File,
            stat.IsRegularFile ? stat.Size : null,
            stat.ModifiedAtUtc);
    }

    private SafeFileHandle OpenAny(string relative)
    {
        try { return OpenDirectory(relative); }
        catch (RootedFileSystemException ex) when (ex.Failure is RootedFileSystemFailure.NotFound or RootedFileSystemFailure.PolicyDenied)
        {
            return OpenFile(relative, NativeFlags.ReadOnly);
        }
    }

    private SafeFileHandle OpenDirectory(string relative)
        => OpenRelative(relative, NativeFlags.ReadOnly | NativeFlags.Directory | NativeFlags.CloseOnExec);

    private SafeFileHandle OpenFile(string relative, int accessFlags)
        => OpenRelative(relative, accessFlags | NativeFlags.NonBlock | NativeFlags.CloseOnExec);

    private SafeFileHandle OpenRelative(string relative, int flags)
    {
        ThrowIfDisposed();
        SafeFileHandle handle;
        if (OperatingSystem.IsLinux())
        {
            handle = Native.OpenAt2(Fd(_rootHandle), relative, flags);
        }
        else
        {
            var segments = relative.Split('/');
            var current = DuplicateRoot();
            try
            {
                for (var index = 0; index < segments.Length; index++)
                {
                    var isLast = index == segments.Length - 1;
                    var nextFlags = isLast
                        ? flags | NativeFlags.NoFollow
                        : NativeFlags.ReadOnly | NativeFlags.Directory | NativeFlags.NoFollow | NativeFlags.CloseOnExec;
                    var next = OpenAt(current, segments[index], nextFlags);
                    current.Dispose();
                    current = next;
                    EnsureSameDevice(current);
                }
                return current;
            }
            catch
            {
                current.Dispose();
                throw;
            }
        }
        EnsureSameDevice(handle);
        return handle;
    }

    private SafeFileHandle OpenOrCreateDirectory(string relative)
    {
        if (relative.Length == 0) return DuplicateRoot();
        var current = DuplicateRoot();
        try
        {
            foreach (var segment in relative.Split('/'))
            {
                SafeFileHandle next;
                try
                {
                    next = OpenAt(current, segment, NativeFlags.ReadOnly | NativeFlags.Directory | NativeFlags.NoFollow | NativeFlags.CloseOnExec);
                }
                catch (RootedFileSystemException ex) when (ex.Failure == RootedFileSystemFailure.NotFound)
                {
                    if (Native.mkdirat(Fd(current), segment, Convert.ToUInt32("700", 8)) != 0 && Marshal.GetLastPInvokeError() != 17)
                    {
                        throw RootedFileSystem.NativeFailure("A parent directory could not be created.", Marshal.GetLastPInvokeError());
                    }
                    next = OpenAt(current, segment, NativeFlags.ReadOnly | NativeFlags.Directory | NativeFlags.NoFollow | NativeFlags.CloseOnExec);
                }
                current.Dispose();
                current = next;
                EnsureSameDevice(current);
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private SafeFileHandle OpenDirectoryOrRoot(string relative)
        => relative.Length == 0 ? DuplicateRoot() : OpenDirectory(relative);

    private SafeFileHandle OpenAt(SafeFileHandle parent, string name, int flags, uint mode = 0)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsLinux())
        {
            handle = Native.OpenAt2(Fd(parent), name, flags, mode);
        }
        else
        {
            var fd = Native.openat(Fd(parent), name, flags, mode);
            if (fd < 0) throw RootedFileSystem.NativeFailure("The requested filesystem entry is unavailable.", Marshal.GetLastPInvokeError());
            handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        }
        EnsureSameDevice(handle);
        return handle;
    }

    private void RenameAt(SafeFileHandle sourceParent, string source, SafeFileHandle destinationParent, string destination, bool overwrite)
    {
        int result;
        if (overwrite)
        {
            result = Native.renameat(Fd(sourceParent), source, Fd(destinationParent), destination);
        }
        else if (OperatingSystem.IsLinux())
        {
            result = Native.renameat2(Fd(sourceParent), source, Fd(destinationParent), destination, NativeFlags.RenameNoReplace);
        }
        else
        {
            result = Native.renameatx_np(Fd(sourceParent), source, Fd(destinationParent), destination, NativeFlags.RenameExclusiveMac);
        }

        if (result != 0)
        {
            throw RootedFileSystem.NativeFailure("The filesystem entry could not be moved.", Marshal.GetLastPInvokeError());
        }
    }

    private void PreserveReplacementPermissions(
        SafeFileHandle parent,
        string leaf,
        SafeFileHandle temporary,
        bool overwrite)
    {
        if (!overwrite) return;
        try
        {
            using var existing = OpenAt(parent, leaf, NativeFlags.ReadOnly | NativeFlags.NoFollow | NativeFlags.CloseOnExec);
            var stat = Native.ReadStat(Fd(existing));
            if (!stat.IsRegularFile || stat.LinkCount > 1) return;
            var permissions = stat.Mode & 0x1FF;
            if (Native.fchmod(Fd(temporary), permissions) != 0)
            {
                throw RootedFileSystem.NativeFailure("File permissions could not be preserved.", Marshal.GetLastPInvokeError());
            }
        }
        catch (RootedFileSystemException ex) when (ex.Failure is RootedFileSystemFailure.NotFound or RootedFileSystemFailure.PolicyDenied)
        {
            // Replacing a link or an entry that raced away is still safe because the
            // replacement is a new inode committed through the anchored parent.
        }
    }

    private void EnsureSameDevice(SafeFileHandle handle)
    {
        var stat = Native.ReadStat(Fd(handle));
        if (stat.Device != _rootDevice)
        {
            handle.Dispose();
            throw new RootedFileSystemException(RootedFileSystemFailure.PolicyDenied, "The requested path crosses a filesystem boundary.");
        }
    }

    private SafeFileHandle DuplicateRoot()
    {
        ThrowIfDisposed();
        var fd = Native.dup(Fd(_rootHandle));
        if (fd < 0) throw RootedFileSystem.NativeFailure("The filesystem root could not be retained.", Marshal.GetLastPInvokeError());
        return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
    }

    private static (string Parent, string Leaf) SplitParent(string relative)
    {
        var separator = relative.LastIndexOf('/');
        return separator < 0 ? (string.Empty, relative) : (relative[..separator], relative[(separator + 1)..]);
    }

    private static int Fd(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();

    private static void TryUnlink(SafeFileHandle parent, string name, bool directory)
        => Native.unlinkat(Fd(parent), name, directory ? NativeFlags.RemoveDirectory : 0);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static RootedFileSystemException InvalidPath()
        => new(RootedFileSystemFailure.InvalidPath, "The path must be a normalized relative path beneath the trusted root.");
}

internal readonly record struct NativeStat(
    ulong Device,
    ulong LinkCount,
    uint Mode,
    long Size,
    DateTimeOffset ModifiedAtUtc)
{
    private const uint FileTypeMask = 0xF000;
    public bool IsDirectory => (Mode & FileTypeMask) == 0x4000;
    public bool IsRegularFile => (Mode & FileTypeMask) == 0x8000;
}

internal static class NativeFlags
{
    public static int ReadOnly => 0;
    public static int WriteOnly => 1;
    public static int Create => OperatingSystem.IsMacOS() ? 0x200 : 0x40;
    public static int Exclusive => OperatingSystem.IsMacOS() ? 0x800 : 0x80;
    public static int Directory => OperatingSystem.IsMacOS()
        ? 0x100000
        : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x4000 : 0x10000;
    public static int NoFollow => OperatingSystem.IsMacOS()
        ? 0x100
        : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x8000 : 0x20000;
    public static int CloseOnExec => OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    public static int NonBlock => OperatingSystem.IsMacOS() ? 0x4 : 0x800;
    public static int RemoveDirectory => OperatingSystem.IsMacOS() ? 0x80 : 0x200;
    public const uint RenameNoReplace = 1;
    public const uint RenameExclusiveMac = 0x4;
}

internal static class Native
{
    private const ulong ResolveNoXdev = 0x01;
    private const ulong ResolveNoMagicLinks = 0x02;
    private const ulong ResolveNoSymlinks = 0x04;
    private const ulong ResolveBeneath = 0x08;

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }

    [DllImport("libc", SetLastError = true)] internal static extern int open(string pathname, int flags, uint mode);
    [DllImport("libc", SetLastError = true)] internal static extern int openat(int dirfd, string pathname, int flags, uint mode);
    [DllImport("libc", SetLastError = true)] internal static extern int mkdirat(int dirfd, string pathname, uint mode);
    [DllImport("libc", SetLastError = true)] internal static extern int unlinkat(int dirfd, string pathname, int flags);
    [DllImport("libc", SetLastError = true)] internal static extern int renameat(int olddirfd, string oldpath, int newdirfd, string newpath);
    [DllImport("libc", SetLastError = true)] internal static extern int renameat2(int olddirfd, string oldpath, int newdirfd, string newpath, uint flags);
    [DllImport("libc", SetLastError = true)] internal static extern int renameatx_np(int olddirfd, string oldpath, int newdirfd, string newpath, uint flags);
    [DllImport("libc", SetLastError = true)] internal static extern int dup(int oldfd);
    [DllImport("libc", SetLastError = true)] internal static extern int fchmod(int fd, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern long lseek(int fd, long offset, int whence);
    [DllImport("libc", SetLastError = true)] private static extern int fstat(int fd, IntPtr statBuffer);
    [DllImport("libc", SetLastError = true)] private static extern IntPtr fdopendir(int fd);
    [DllImport("libc", SetLastError = true)] private static extern IntPtr readdir(IntPtr directory);
    [DllImport("libc", SetLastError = true)] private static extern int closedir(IntPtr directory);
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long syscall_openat2(long number, int dirfd, string pathname, ref OpenHow how, nuint size);

    internal static SafeFileHandle OpenAt2(int dirfd, string pathname, int flags, uint mode = 0)
    {
        var how = new OpenHow
        {
            Flags = unchecked((uint)flags),
            Mode = mode,
            Resolve = ResolveBeneath | ResolveNoMagicLinks | ResolveNoSymlinks | ResolveNoXdev
        };
        const long OpenAt2Syscall = 437; // x86_64 and arm64
        var fd = syscall_openat2(OpenAt2Syscall, dirfd, pathname, ref how, (nuint)Marshal.SizeOf<OpenHow>());
        if (fd < 0)
        {
            throw RootedFileSystem.NativeFailure("Secure descriptor-relative filesystem access failed.", Marshal.GetLastPInvokeError());
        }
        return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
    }

    internal static NativeStat ReadStat(int fd)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            Span<byte> zero = new byte[256];
            Marshal.Copy(zero.ToArray(), 0, buffer, zero.Length);
            if (fstat(fd, buffer) != 0)
            {
                throw RootedFileSystem.NativeFailure("Filesystem metadata is unavailable.", Marshal.GetLastPInvokeError());
            }

            ulong device;
            ulong links;
            uint mode;
            long size;
            long modifiedSeconds;
            long modifiedNanoseconds;
            if (OperatingSystem.IsMacOS())
            {
                device = unchecked((uint)Marshal.ReadInt32(buffer, 0));
                mode = unchecked((ushort)Marshal.ReadInt16(buffer, 4));
                links = unchecked((ushort)Marshal.ReadInt16(buffer, 6));
                size = Marshal.ReadInt64(buffer, 96);
                modifiedSeconds = Marshal.ReadInt64(buffer, 48);
                modifiedNanoseconds = Marshal.ReadInt64(buffer, 56);
            }
            else
            {
                device = unchecked((ulong)Marshal.ReadInt64(buffer, 0));
                if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
                {
                    mode = unchecked((uint)Marshal.ReadInt32(buffer, 16));
                    links = unchecked((uint)Marshal.ReadInt32(buffer, 20));
                }
                else
                {
                    links = unchecked((ulong)Marshal.ReadInt64(buffer, 16));
                    mode = unchecked((uint)Marshal.ReadInt32(buffer, 24));
                }
                size = Marshal.ReadInt64(buffer, 48);
                modifiedSeconds = Marshal.ReadInt64(buffer, 88);
                modifiedNanoseconds = Marshal.ReadInt64(buffer, 96);
            }

            var modified = DateTimeOffset.FromUnixTimeSeconds(modifiedSeconds).AddTicks(modifiedNanoseconds / 100);
            return new NativeStat(device, links, mode, size, modified);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static IReadOnlyList<string> ReadDirectoryNames(int directoryFd)
    {
        var duplicate = dup(directoryFd);
        if (duplicate < 0) throw RootedFileSystem.NativeFailure("The directory could not be enumerated.", Marshal.GetLastPInvokeError());
        if (lseek(duplicate, 0, 0) < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            new SafeFileHandle((IntPtr)duplicate, ownsHandle: true).Dispose();
            throw RootedFileSystem.NativeFailure("The directory could not be enumerated.", error);
        }
        var directory = fdopendir(duplicate);
        if (directory == IntPtr.Zero)
        {
            var error = Marshal.GetLastPInvokeError();
            new SafeFileHandle((IntPtr)duplicate, ownsHandle: true).Dispose();
            throw RootedFileSystem.NativeFailure("The directory could not be enumerated.", error);
        }

        try
        {
            var names = new List<string>();
            while (true)
            {
                Marshal.SetLastPInvokeError(0);
                var entry = readdir(directory);
                if (entry == IntPtr.Zero)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error != 0) throw RootedFileSystem.NativeFailure("The directory could not be enumerated.", error);
                    break;
                }

                var nameOffset = OperatingSystem.IsMacOS() ? 21 : 19;
                var name = Marshal.PtrToStringUTF8(IntPtr.Add(entry, nameOffset));
                if (!string.IsNullOrEmpty(name) && name is not "." and not "..") names.Add(name);
            }
            return names;
        }
        finally
        {
            closedir(directory);
        }
    }
}
