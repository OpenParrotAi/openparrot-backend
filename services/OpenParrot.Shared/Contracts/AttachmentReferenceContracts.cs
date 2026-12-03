namespace OpenParrot.Shared.Contracts;

public sealed record AttachmentReferencePage(
    IReadOnlyList<string> StorageKeys,
    string? NextCursor);
