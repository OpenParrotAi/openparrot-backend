namespace OpenParrot.Shared.Contracts;

public enum WorkspaceEntryKind
{
    File,
    Directory
}

public sealed record WorkspaceProfile(
    string WorkspaceId,
    string DisplayName,
    string UserId,
    string AccessMode,
    string RootKind,
    bool ReadOnly,
    DateTimeOffset UpdatedAt,
    bool IsRuntimePersonalVault = false,
    bool CanDelete = true,
    bool CanShare = false,
    string? Description = null
);

public sealed record WorkspaceDirectoryListing(
    string WorkspaceId,
    string Path,
    IReadOnlyList<WorkspaceEntry> Entries
);

public sealed record WorkspaceFolderListResponse(
    string WorkspaceId,
    string? Query,
    IReadOnlyList<WorkspaceEntry> Folders
);

public sealed record WorkspaceEntry(
    string WorkspaceId,
    string Path,
    string Name,
    WorkspaceEntryKind Kind,
    long? Size,
    DateTimeOffset? ModifiedAt,
    string? ContentType,
    bool IsPreviewable,
    string? PlanId = null,
    string? OwnerUserId = null,
    string? Status = null,
    bool CanDelete = false,
    bool CanShare = false
);

public sealed record WorkspaceFilePreview(
    string WorkspaceId,
    string Path,
    string Name,
    string ContentType,
    long Size,
    DateTimeOffset? ModifiedAt,
    bool Truncated,
    string? Text,
    string? Version = null
);

public sealed record WorkspaceFileSaveRequest(
    string Path,
    string Text,
    string? ExpectedVersion = null
);

public sealed record WorkspaceFileCreateRequest(
    string FolderPath,
    string Name,
    string? Text = null,
    string? Kind = null
);

public sealed record WorkspaceFolderCreateRequest(
    string FolderPath,
    string Name
);

public sealed record WorkspaceEntryRenameRequest(
    string Path,
    string Name
);

public sealed record WorkspaceEntryMoveRequest(
    string Path,
    string DestinationFolderPath
);

public sealed record WorkspaceEntryDeleteRequest(
    string Path,
    bool Recursive = false
);

public sealed record WorkspaceMarkdownImportRequest(
    string FolderPath,
    string FileName,
    string Text
);

public sealed record WorkspaceSearchResponse(
    string WorkspaceId,
    string Query,
    IReadOnlyList<WorkspaceSearchResult> Results
);

public sealed record WorkspaceSearchResult(
    string WorkspaceId,
    string Path,
    string Name,
    int? LineNumber,
    string Snippet,
    DateTimeOffset? ModifiedAt,
    long? Size
);

public sealed record WorkspaceVaultToolRequest(string ArgumentsJson, string? ProjectFolderPath = null);

public sealed record WorkspaceVaultToolResponse(string ResultJson);

public sealed record WorkspaceArtifact(
    string ArtifactId,
    string WorkspaceId,
    string Path,
    string Name,
    string ArtifactKind,
    string? RunId = null,
    string? StepId = null,
    string? AgentId = null,
    string? PlanId = null,
    string? NodeId = null,
    long? Size = null,
    string? Sha256 = null,
    DateTimeOffset? CreatedAt = null,
    DateTimeOffset? UpdatedAt = null
);
