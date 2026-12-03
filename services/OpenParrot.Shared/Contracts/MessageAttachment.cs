namespace OpenParrot.Shared.Contracts;

public enum AttachmentKind
{
    Image,
    Audio,
    Document,
    Video,
    Binary
}

public sealed record MessageAttachment(
    string AttachmentId,
    AttachmentKind Kind,
    string MediaType,
    string? Base64Data = null,
    string? FileName = null,
    int? SizeBytes = null,
    string? StoragePath = null,
    string? TranscriptText = null,
    string? TranscriptLanguage = null
);