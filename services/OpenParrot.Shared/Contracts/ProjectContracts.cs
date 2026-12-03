namespace OpenParrot.Shared.Contracts;

public sealed record ProjectRecord(string ProjectId, string Name, string Goal, string Instructions,
    bool Archived, string FolderPath, DateTimeOffset UpdatedAt, long Revision);
public sealed record ProjectWrite(string Name, string Goal = "", string Instructions = "", bool Archived = false, long? Revision = null);
public sealed record ProjectSourceWrite(string Path);
public sealed record ProjectSourceAssign(string Path, string OperationId);
public sealed record ProjectSourceAssignment(string PreviousPath, string Path);
public sealed record ProjectSourceRecord(string Path, string Status, string? Version = null);
public sealed record ChatProjectWrite(string? ProjectId);
public sealed record ProjectSearchRequest(string Query, string? Path = null, string? Version = null, int Offset = 0);
public sealed record ProjectSection(string Path, string Version, int Offset, string Text, string Reference, double Score = 0);
public sealed record ProjectSearchResponse(string Mode, IReadOnlyList<ProjectSection> Sections, bool Incomplete, string? Notice = null);
public sealed record ProjectNoteWrite(string OperationId, string Title, string Content, string? ChatSessionId = null,
    string? MessageId = null, string? Path = null, string? ExpectedVersion = null);
public sealed record ProjectIndexStatus(string State, int Documents, int Sections, DateTimeOffset? LastIndexedAt);
public sealed record ProjectFolderStatus(string FolderPath, string Status);
public sealed record ProjectEmbeddingConfiguration(string Provider = "", string Model = "", string ModelVersion = "",
    string DocumentPrefix = "", string QueryPrefix = "", string Generation = "", string ConnectionVersion = "");
public sealed record ProjectEmbedRequest(IReadOnlyList<string> Inputs, bool Query = false);
public sealed record ProjectEmbedResponse(string Generation, IReadOnlyList<float[]> Vectors);
public sealed record ProjectFileRequest(string FolderPath, IReadOnlyList<string> Paths, string? ReadPath = null,
    ProjectNoteWrite? Note = null, bool Provision = false, bool UserOperation = false, string? AfterPath = null,
    string? ProjectId = null, bool FolderOnly = false, bool ResolveLegacyFolder = false, bool RequireOwnership = false,
    ProjectSourceAssign? Assignment = null);
public sealed record ProjectFile(string Path, string Version, string? Text, string Status);
public sealed record ProjectFilesResponse(IReadOnlyList<ProjectFile> Files, bool Incomplete = false, string? NextPath = null,
    ProjectFolderStatus? Folder = null, bool FolderOccupied = false, ProjectSourceAssignment? Assignment = null);
