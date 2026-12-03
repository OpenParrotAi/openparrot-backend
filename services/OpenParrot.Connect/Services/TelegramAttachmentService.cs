using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services;

public sealed class TelegramAttachmentService(
    EgressChannelClient egress,
    AttachmentFileStore attachmentFileStore,
    ILogger<TelegramAttachmentService> logger)
{
    public string ResolveText(string? text, string? caption)
    {
        return !string.IsNullOrWhiteSpace(text)
            ? text
            : caption ?? string.Empty;
    }

    internal async Task<IReadOnlyList<MessageAttachment>?> DownloadAsync(
        string agentId,
        IReadOnlyList<TelegramPhotoSize>? photos,
        TelegramFileAttachment? document,
        TelegramFileAttachment? audio,
        TelegramFileAttachment? voice,
        TelegramFileAttachment? video,
        CancellationToken cancellationToken, string? userId = null)
    {
        var candidates = new List<MessageAttachment>();

        var largestPhoto = photos?
            .OrderByDescending(photo => photo.FileSize ?? 0)
            .ThenByDescending(photo => photo.Width * photo.Height)
            .FirstOrDefault();
        if (largestPhoto is not null)
        {
            var attachment = await DownloadOneAsync(agentId, largestPhoto.FileId, AttachmentKind.Image, "image/jpeg", null, largestPhoto.FileSize, cancellationToken, userId);
            if (attachment is not null)
            {
                candidates.Add(attachment);
            }
        }

        var fileAttachments = new (TelegramFileAttachment? File, AttachmentKind Kind, string DefaultMediaType)[]
        {
            (document, AttachmentKind.Document, "application/octet-stream"),
            (audio, AttachmentKind.Audio, "audio/mpeg"),
            (voice, AttachmentKind.Audio, "audio/ogg"),
            (video, AttachmentKind.Video, "video/mp4")
        };

        foreach (var candidate in fileAttachments)
        {
            if (candidate.File is null)
            {
                continue;
            }

            var attachment = await DownloadOneAsync(
                agentId,
                candidate.File.FileId,
                candidate.Kind,
                candidate.File.MimeType ?? candidate.DefaultMediaType,
                candidate.File.FileName,
                candidate.File.FileSize,
                cancellationToken, userId);
            if (attachment is not null)
            {
                candidates.Add(attachment);
            }
        }

        return candidates.Count > 0 ? candidates : null;
    }

    private async Task<MessageAttachment?> DownloadOneAsync(
        string agentId,
        string fileId,
        AttachmentKind kind,
        string mediaType,
        string? fileName,
        int? fileSize,
        CancellationToken cancellationToken, string? userId = null)
    {
        try
        {
            var downloaded = await egress.DownloadTelegramAsync(agentId, fileId, cancellationToken);
            if (!downloaded.Success || string.IsNullOrWhiteSpace(downloaded.Base64Data))
            {
                return null;
            }
            var temporaryAttachment = new MessageAttachment(
                AttachmentId: $"telegram-{fileId}",
                Kind: kind,
                MediaType: downloaded.MediaType ?? mediaType,
                Base64Data: downloaded.Base64Data,
                FileName: fileName ?? downloaded.FileName,
                SizeBytes: fileSize ?? checked((int)downloaded.SizeBytes));

            return await attachmentFileStore.PersistAsync(agentId, temporaryAttachment, cancellationToken, userId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to download Telegram attachment {FileId} for agent {AgentId}.", fileId, agentId);
            return null;
        }
    }
}

internal sealed record TelegramPhotoSize(
    [property: JsonPropertyName("file_id")] string FileId,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("file_size")] int? FileSize = null);

internal sealed record TelegramFileAttachment(
    [property: JsonPropertyName("file_id")] string FileId,
    [property: JsonPropertyName("file_name")] string? FileName = null,
    [property: JsonPropertyName("mime_type")] string? MimeType = null,
    [property: JsonPropertyName("file_size")] int? FileSize = null);
