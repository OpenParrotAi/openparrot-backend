using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Attachments;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Data;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services;

public sealed class AttachmentFileStore(IConfiguration config, OpenParrotCapacityPolicyOptions policy, IUserLifecycleClient? userLifecycle = null)
{
    private readonly string _rootPath = AttachmentStorageLocator.ResolveRootPath(config);
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public async Task<IReadOnlyList<MessageAttachment>?> PersistAsync(string agentId, IReadOnlyList<MessageAttachment>? attachments, CancellationToken cancellationToken, string? userId = null)
    {
        if (attachments is null || attachments.Count == 0)
        {
            return null;
        }
        if (attachments.Count > policy.AttachmentCount)
            throw new InvalidDataException("Attachment count exceeds the configured limit.");

        var normalized = new List<MessageAttachment>(attachments.Count);
        foreach (var attachment in attachments)
        {
            normalized.Add(await PersistAsync(agentId, attachment, cancellationToken, userId));
        }

        return normalized;
    }

    public async Task<MessageAttachment> PersistAsync(string agentId, MessageAttachment attachment, CancellationToken cancellationToken, string? userId = null)
    {
        if (string.IsNullOrWhiteSpace(attachment.Base64Data))
        {
            return attachment;
        }
        if (userId is not null && userLifecycle is not null && !await userLifecycle.IsActiveAsync(userId, cancellationToken))
            throw new InvalidOperationException("User attachment writes are disabled.");

        var maximumEncodedLength = checked(((policy.AttachmentBytes + 2) / 3) * 4);
        if (attachment.Base64Data.Length > maximumEncodedLength)
            throw new InvalidDataException("Attachment exceeds the configured per-item limit.");
        var bytes = Convert.FromBase64String(attachment.Base64Data);
        if (bytes.LongLength > policy.AttachmentBytes)
            throw new InvalidDataException("Attachment exceeds the configured per-item limit.");
        var marker = userId is null ? null : Path.Combine(_rootPath, ".erasure-tombstones", UserErasureFence.Hash(userId));
        var agentMarker = Path.Combine(_rootPath, ".erasure-agent-tombstones", UserErasureFence.Hash($"AgentId:{agentId}"));
        var userRoot = userId is null ? Path.Combine(_rootPath, SanitizePathSegment(agentId))
            : Path.Combine(_rootPath, ".users", UserErasureFence.Hash(userId), SanitizePathSegment(agentId));
        var directory = Path.Combine(userRoot, DateTime.UtcNow.ToString("yyyyMMdd"));
        var extension = ResolveExtension(attachment);
        var fileName = $"{Guid.NewGuid():N}{extension}";
        var fullPath = Path.Combine(directory, fileName);
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            AttachmentRetentionPruner.EnsureNoLinks(_rootPath, fullPath);
            if (File.Exists(agentMarker) || marker is not null && File.Exists(marker)) throw new InvalidOperationException("User attachments have been erased.");
            var currentBytes = Directory.Exists(userRoot)
                ? Directory.EnumerateFiles(userRoot, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length)
                : 0L;
            if (currentBytes > policy.PerUserAttachmentBytes - bytes.LongLength)
                throw new InvalidDataException("The per-user attachment quota is exhausted.");

            Directory.CreateDirectory(directory);
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!);
            var percentageReserve = checked(drive.TotalSize * policy.GlobalWriteReservePercent / 100);
            var requiredReserve = Math.Max(policy.GlobalWriteReserveBytes, percentageReserve);
            if (drive.AvailableFreeSpace - bytes.LongLength < requiredReserve)
                throw new IOException("Attachment writes are temporarily blocked by the configured storage reserve.");
            await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken);
            if (File.Exists(agentMarker) || marker is not null && File.Exists(marker))
            {
                File.Delete(fullPath);
                throw new InvalidOperationException("User attachments have been erased.");
            }
        }
        finally
        {
            _writeGate.Release();
        }

        return attachment with
        {
            SizeBytes = bytes.Length,
            StoragePath = fullPath
        };
    }
    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }

    private static string ResolveExtension(MessageAttachment attachment)
    {
        if (!string.IsNullOrWhiteSpace(attachment.FileName))
        {
            var extension = Path.GetExtension(attachment.FileName);
            if (!string.IsNullOrWhiteSpace(extension))
            {
                return extension;
            }
        }

        return attachment.MediaType.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "application/pdf" => ".pdf",
            "audio/ogg" => ".ogg",
            "audio/mpeg" => ".mp3",
            "audio/wav" => ".wav",
            "video/mp4" => ".mp4",
            _ => ".bin"
        };
    }
}
