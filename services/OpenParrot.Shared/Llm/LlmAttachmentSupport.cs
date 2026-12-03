using OpenParrot.Shared.Contracts;

namespace OpenParrot.Shared.Llm;

public static class LlmAttachmentSupport
{
    public static bool HasAttachments(IReadOnlyList<MessageAttachment>? attachments)
    {
        return attachments is { Count: > 0 };
    }

    public static string AppendAttachmentNotice(string? text, IReadOnlyList<MessageAttachment>? attachments)
    {
        if (!HasAttachments(attachments))
        {
            return text ?? string.Empty;
        }

        var notice = BuildAttachmentSupplement(attachments!);
        if (string.IsNullOrWhiteSpace(notice))
        {
            return text ?? string.Empty;
        }

        return string.IsNullOrWhiteSpace(text)
            ? notice
            : $"{text}\n\n{notice}";
    }

    public static string BuildAttachmentSupplement(IReadOnlyList<MessageAttachment> attachments)
    {
        var sections = new List<string>();
        var omitted = new List<MessageAttachment>();

        foreach (var attachment in attachments)
        {
            if (TryBuildTranscriptFallback(attachment) is { } transcriptFallback)
            {
                sections.Add(transcriptFallback);
                continue;
            }

            omitted.Add(attachment);
        }

        if (omitted.Count > 0)
        {
            sections.Add(BuildAttachmentNotice(omitted));
        }

        return string.Join("\n\n", sections.Where(section => !string.IsNullOrWhiteSpace(section)));
    }

    public static string BuildAttachmentNotice(IReadOnlyList<MessageAttachment> attachments)
    {
        var preview = attachments
            .Take(3)
            .Select(DescribeAttachment)
            .ToArray();
        var suffix = attachments.Count > preview.Length
            ? $" and {attachments.Count - preview.Length} more"
            : string.Empty;

        return $"Unsupported attachments were omitted from the provider payload: {string.Join(", ", preview)}{suffix}.";
    }

    public static string DescribeAttachment(MessageAttachment attachment)
    {
        var label = attachment.Kind.ToString().ToLowerInvariant();
        return string.IsNullOrWhiteSpace(attachment.FileName)
            ? $"{label} ({attachment.MediaType})"
            : $"{label} ({attachment.MediaType}, file={attachment.FileName})";
    }

    public static string? TryBuildTranscriptFallback(MessageAttachment attachment)
    {
        if (!IsAudio(attachment) || string.IsNullOrWhiteSpace(attachment.TranscriptText))
        {
            return null;
        }

        var sourceLabel = string.IsNullOrWhiteSpace(attachment.FileName)
            ? "audio input"
            : $"audio file '{attachment.FileName}'";
        var languageLabel = string.IsNullOrWhiteSpace(attachment.TranscriptLanguage)
            ? string.Empty
            : $" (language={attachment.TranscriptLanguage})";

        return $"Transcript for {sourceLabel}{languageLabel}:\n{attachment.TranscriptText.Trim()}";
    }

    public static string ToDataUri(MessageAttachment attachment)
    {
        return $"data:{attachment.MediaType};base64,{ResolveBase64Data(attachment)}";
    }

    public static string? TryResolveBase64Data(MessageAttachment attachment)
    {
        if (!string.IsNullOrWhiteSpace(attachment.Base64Data))
        {
            return attachment.Base64Data;
        }

        if (string.IsNullOrWhiteSpace(attachment.StoragePath) || !File.Exists(attachment.StoragePath))
        {
            return null;
        }

        return Convert.ToBase64String(File.ReadAllBytes(attachment.StoragePath));
    }

    public static string ResolveBase64Data(MessageAttachment attachment)
    {
        return TryResolveBase64Data(attachment)
            ?? throw new InvalidOperationException($"Attachment '{attachment.AttachmentId}' payload is unavailable.");
    }

    public static bool IsImage(MessageAttachment attachment)
    {
        return attachment.Kind == AttachmentKind.Image
            || attachment.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAudio(MessageAttachment attachment)
    {
        return attachment.Kind == AttachmentKind.Audio
            || attachment.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPdfDocument(MessageAttachment attachment)
    {
        return attachment.Kind == AttachmentKind.Document
            && string.Equals(attachment.MediaType, "application/pdf", StringComparison.OrdinalIgnoreCase);
    }

    public static string? TryGetOpenAiAudioFormat(MessageAttachment attachment)
    {
        return attachment.MediaType.ToLowerInvariant() switch
        {
            "audio/wav" or "audio/x-wav" => "wav",
            "audio/mpeg" or "audio/mp3" => "mp3",
            _ => null
        };
    }
}
