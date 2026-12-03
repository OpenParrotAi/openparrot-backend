using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.ToolRunner;

internal enum ToolRunnerExecutionStateKind
{
    Acquired,
    Completed,
    Uncertain,
    Conflict
}

internal readonly record struct ToolRunnerExecutionStateResult(ToolRunnerExecutionStateKind Kind);

/// <summary>
/// Durable, controller-only execution tombstones. The store intentionally does
/// not persist requests, bundles, runtime environment values, responses, or
/// command output. A pending tombstone is committed before any dependency is
/// called, and a completed tombstone only records that the one permitted
/// attempt reached a terminal outcome.
/// </summary>
internal sealed class ToolRunnerExecutionStateStore
{
    internal const string DirectoryConfigurationKey = "OpenParrot:ToolRunner:ControllerStateDirectory";
    internal const string DefaultDirectory = "/var/lib/openparrot-tool-runner/executions";

    private const int CurrentVersion = 1;
    private const string PendingState = "pending";
    private const string CompletedState = "completed";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly int _maxEntries;
    private readonly int _maxStateFileBytes;
    private readonly Action<string> _synchronizeDirectory;

    public ToolRunnerExecutionStateStore(IConfiguration configuration, OpenParrotToolRunnerPolicyOptions policy)
        : this(
            configuration[DirectoryConfigurationKey] ?? DefaultDirectory,
            policy.RetainedExecutionCount,
            maxStateFileBytes: policy.StateFileBytes)
    {
    }

    internal ToolRunnerExecutionStateStore(
        string directory,
        int maxEntries,
        Action<string>? synchronizeDirectory = null,
        int maxStateFileBytes = 4096)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory))
        {
            throw new InvalidOperationException(
                $"{DirectoryConfigurationKey} must be an absolute path beneath a dedicated controller-only directory.");
        }

        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(_directory, Path.GetPathRoot(_directory), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{DirectoryConfigurationKey} must not be a filesystem root.");
        }

        if (maxEntries <= 0 || maxStateFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        _maxEntries = maxEntries;
        _maxStateFileBytes = maxStateFileBytes;
        _synchronizeDirectory = synchronizeDirectory ?? SynchronizeDirectory;
        Directory.CreateDirectory(_directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                _directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public ToolRunnerExecutionStateResult Acquire(string executionId, string fingerprint)
    {
        lock (_gate)
        {
            var statePath = GetStatePath(executionId);
            if (File.Exists(statePath))
            {
                return ReadExisting(statePath, fingerprint);
            }

            try
            {
                var retained = Directory.EnumerateFiles(_directory, "*.json", SearchOption.TopDirectoryOnly)
                    .Take(_maxEntries)
                    .Count();
                if (retained >= _maxEntries)
                {
                    return new(ToolRunnerExecutionStateKind.Uncertain);
                }

                var record = new PersistedExecutionState(
                    CurrentVersion,
                    fingerprint,
                    PendingState,
                    DateTimeOffset.UtcNow,
                    null);
                if (TryCreateExclusively(statePath, record))
                {
                    // Flush(true) makes the tombstone contents durable, while
                    // syncing its parent makes the CreateNew directory entry
                    // durable. Never dispatch unless both barriers succeed.
                    _synchronizeDirectory(_directory);
                    return new(ToolRunnerExecutionStateKind.Acquired);
                }

                return ReadExisting(statePath, fingerprint);
            }
            catch (Exception ex) when (IsSafeStorageFailure(ex))
            {
                return new(ToolRunnerExecutionStateKind.Uncertain);
            }
        }
    }

    public bool MarkCompleted(string executionId, string fingerprint)
    {
        lock (_gate)
        {
            var statePath = GetStatePath(executionId);
            try
            {
                var existing = ReadExisting(statePath, fingerprint);
                if (existing.Kind == ToolRunnerExecutionStateKind.Completed)
                {
                    return true;
                }

                if (existing.Kind != ToolRunnerExecutionStateKind.Uncertain
                    || !TryReadRecord(statePath, out var pending)
                    || pending is null
                    || !IsValidRecord(pending)
                    || !FixedTimeEquals(pending.Fingerprint, fingerprint)
                    || !string.Equals(pending.State, PendingState, StringComparison.Ordinal))
                {
                    return false;
                }

                var completed = pending with
                {
                    State = CompletedState,
                    CompletedAt = DateTimeOffset.UtcNow
                };
                ReplaceAtomically(statePath, completed);
                return true;
            }
            catch (Exception ex) when (IsSafeStorageFailure(ex))
            {
                return false;
            }
        }
    }

    private ToolRunnerExecutionStateResult ReadExisting(string statePath, string fingerprint)
    {
        if (!TryReadRecord(statePath, out var record) || record is null || !IsValidRecord(record))
        {
            return new(ToolRunnerExecutionStateKind.Uncertain);
        }

        if (!FixedTimeEquals(record.Fingerprint, fingerprint))
        {
            return new(ToolRunnerExecutionStateKind.Conflict);
        }

        return new(string.Equals(record.State, CompletedState, StringComparison.Ordinal)
            ? ToolRunnerExecutionStateKind.Completed
            : ToolRunnerExecutionStateKind.Uncertain);
    }

    private bool TryReadRecord(string statePath, out PersistedExecutionState? record)
    {
        record = null;
        try
        {
            var info = new FileInfo(statePath);
            if (!info.Exists || info.Length <= 0 || info.Length > _maxStateFileBytes)
            {
                return false;
            }

            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            var bytes = File.ReadAllBytes(statePath);
            if (bytes.Length <= 0 || bytes.Length > _maxStateFileBytes)
            {
                return false;
            }

            record = JsonSerializer.Deserialize<PersistedExecutionState>(bytes, JsonOptions);
            return record is not null;
        }
        catch (Exception ex) when (IsSafeStorageFailure(ex) || ex is JsonException)
        {
            return false;
        }
    }

    private static bool IsValidRecord(PersistedExecutionState record)
    {
        if (record.Version != CurrentVersion
            || record.Fingerprint.Length != 64
            || !record.Fingerprint.All(Uri.IsHexDigit)
            || record.CreatedAt == default)
        {
            return false;
        }

        return record.State switch
        {
            PendingState => record.CompletedAt is null,
            CompletedState => record.CompletedAt is not null,
            _ => false
        };
    }

    private bool TryCreateExclusively(string statePath, PersistedExecutionState record)
    {
        try
        {
            // CreateNew is the cross-process claim. If the process stops after
            // file creation but before the bounded record is fully flushed,
            // the final path remains as an invalid tombstone and future callers
            // fail uncertain instead of replaying the command.
            WriteRecord(statePath, record);
            return true;
        }
        catch (IOException) when (File.Exists(statePath))
        {
            return false;
        }
    }

    private void ReplaceAtomically(string statePath, PersistedExecutionState record)
    {
        var temporaryPath = GetTemporaryPath();
        try
        {
            WriteRecord(temporaryPath, record);
            File.Move(temporaryPath, statePath, overwrite: true);
            // The original durable pending entry remains replay-safe if this
            // sync fails or power is lost. A successful sync durably commits
            // the atomic pending-to-completed rename.
            _synchronizeDirectory(_directory);
        }
        finally
        {
            TryDeleteTemporary(temporaryPath);
        }
    }

    private void WriteRecord(string path, PersistedExecutionState record)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        if (bytes.Length > _maxStateFileBytes)
        {
            throw new InvalidOperationException("The ToolRunner execution tombstone exceeded its fixed size limit.");
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.WriteThrough
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static void SynchronizeDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows persists the write-through file/rename through its own
            // file APIs and does not expose POSIX directory fsync semantics.
            return;
        }

        var descriptor = PosixFile.Open(directory, 0);
        if (descriptor < 0)
        {
            throw CreatePosixIOException("open");
        }

        try
        {
            if (PosixFile.Fsync(descriptor) != 0)
            {
                throw CreatePosixIOException("fsync");
            }
        }
        finally
        {
            _ = PosixFile.Close(descriptor);
        }
    }

    private static IOException CreatePosixIOException(string operation)
    {
        var error = Marshal.GetLastPInvokeError();
        return new IOException(
            $"The ToolRunner execution state directory {operation} operation failed.",
            new Win32Exception(error));
    }

    private string GetStatePath(string executionId)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(executionId));
        return Path.Combine(_directory, $"{Convert.ToHexString(digest).ToLowerInvariant()}.json");
    }

    private string GetTemporaryPath() =>
        Path.Combine(_directory, $".state-{Guid.NewGuid():N}.tmp");

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.ASCII.GetBytes(left);
        var rightBytes = Encoding.ASCII.GetBytes(right);
        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static bool IsSafeStorageFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or DllNotFoundException
            or EntryPointNotFoundException
            or System.Security.SecurityException;

    private static void TryDeleteTemporary(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (IsSafeStorageFailure(ex))
        {
            // A random-name temporary file contains only a bounded tombstone.
            // It is ignored by state enumeration and can be removed by an
            // operator without changing execution identity semantics.
        }
    }

    private sealed record PersistedExecutionState(
        int Version,
        string Fingerprint,
        string State,
        DateTimeOffset CreatedAt,
        DateTimeOffset? CompletedAt);

    private static class PosixFile
    {
        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        internal static extern int Open(string path, int flags);

        [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
        internal static extern int Fsync(int descriptor);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        internal static extern int Close(int descriptor);
    }
}
