using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Message-content + attachment-validation helpers used by the inbound
/// message endpoints (Telegram, Email, API).
/// </summary>
internal static class MessageValidationHelpers
{
    public static bool HasMessageContent(string? message, IReadOnlyList<MessageAttachment>? attachments) =>
        !string.IsNullOrWhiteSpace(message) || attachments is { Count: > 0 };

    public static string? ValidateAttachments(IReadOnlyList<MessageAttachment>? attachments, OpenParrotCapacityPolicyOptions policy)
    {
        if (attachments is null || attachments.Count == 0)
        {
            return null;
        }

        if (attachments.Count > policy.AttachmentCount)
            return $"A request may contain at most {policy.AttachmentCount} attachments.";

        long totalBytes = 0;
        foreach (var attachment in attachments)
        {
            if (string.IsNullOrWhiteSpace(attachment.AttachmentId))
            {
                return "attachmentId is required for each attachment.";
            }

            if (string.IsNullOrWhiteSpace(attachment.MediaType))
            {
                return $"Attachment '{attachment.AttachmentId}' is missing mediaType.";
            }

            if (string.IsNullOrWhiteSpace(attachment.Base64Data) && string.IsNullOrWhiteSpace(attachment.StoragePath))
            {
                return $"Attachment '{attachment.AttachmentId}' is missing base64Data or storagePath.";
            }

            if (string.IsNullOrWhiteSpace(attachment.Base64Data))
            {
                continue;
            }

            var maximumEncodedLength = checked(((policy.AttachmentBytes + 2) / 3) * 4);
            if (attachment.Base64Data.Length > maximumEncodedLength)
                return $"Attachment '{attachment.AttachmentId}' exceeds the configured per-item limit.";

            try
            {
                var bytes = Convert.FromBase64String(attachment.Base64Data);
                if (bytes.Length == 0)
                {
                    return $"Attachment '{attachment.AttachmentId}' decoded to an empty payload.";
                }

                if (bytes.LongLength > policy.AttachmentBytes)
                {
                    return $"Attachment '{attachment.AttachmentId}' exceeds the configured per-item limit.";
                }
                totalBytes = checked(totalBytes + bytes.LongLength);
                if (totalBytes > policy.AttachmentTotalBytes)
                    return "The decoded attachment total exceeds the configured request limit.";
            }
            catch (FormatException)
            {
                return $"Attachment '{attachment.AttachmentId}' has invalid base64Data.";
            }
        }

        return null;
    }
}
