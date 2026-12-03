using System.Text.Json;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Workspace.Services;

internal sealed class WorkspaceVaultToolService(WorkspaceFileService files)
{
    public async Task<string> ExecuteAsync(
        string operation,
        UserVaultProfile profile,
        string argumentsJson,
        CancellationToken cancellationToken,
        string? projectFolder = null)
    {
        var mode = PersonalVaultAccess.EffectiveAgentMode(profile);
        if (mode == "none")
            throw new WorkspaceAccessException("Agent access to the personal vault is disabled.", StatusCodes.Status403Forbidden);
        // The underlying file service retains all path and folder restrictions.
        profile = profile with { AccessMode = mode };
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        var args = document.RootElement;
        var workspaceId = profile.WorkspaceId;

        return operation switch
        {
            "vault_info" => JsonSerializer.Serialize(new
            {
                enabled = profile.Enabled,
                vaultName = profile.DisplayName,
                workspaceId,
                accessMode = profile.AccessMode,
                instructionsMarkdown = profile.InstructionsMarkdown,
                defaultInboxFolder = projectFolder ?? profile.DefaultInboxFolder,
                templatesFolder = profile.TemplatesFolder,
                allowedWriteFolders = profile.AllowedWriteFolders ?? [],
                deniedFolders = new[] { ".obsidian" }.Concat(profile.DeniedFolders ?? []).Distinct(StringComparer.OrdinalIgnoreCase),
                linkStyle = profile.LinkStyle,
                conflictPolicy = profile.ConflictPolicy,
                updatedAt = profile.UpdatedAt
            }, JsonSerializerOptions.Web),
            "vault_read_note" => ReadNote(profile, workspaceId, RequiredString(args, "path", ".md")),
            "vault_read_file" => ReadFile(profile, workspaceId, RequiredString(args, "path")),
            "vault_list_folder" => ListFolder(profile, workspaceId, OptionalString(args, "path")),
            "vault_search" => await SearchAsync(profile, workspaceId, args, cancellationToken),
            "vault_create_note" => CreateNote(profile, workspaceId, args, projectFolder),
            "vault_write_file" => WriteFile(profile, workspaceId, args, projectFolder),
            "vault_append_note" => await AppendNoteAsync(profile, workspaceId, args, cancellationToken),
            "vault_delete_note" => DeleteNote(profile, workspaceId, RequiredString(args, "path", ".md")),
            "vault_create_folder" => CreateFolder(profile, workspaceId, RequiredString(args, "path"), projectFolder),
            "vault_delete_folder" => DeleteFolder(profile, workspaceId, args),
            _ => throw new WorkspaceAccessException("Unsupported vault operation.", StatusCodes.Status400BadRequest)
        };
    }

    private string ReadNote(UserVaultProfile profile, string workspaceId, string path)
    {
        var preview = files.PreviewFile(profile, workspaceId, path);
        if (preview.Truncated || preview.Text is null)
            throw new WorkspaceAccessException("Vault note is too large to inspect.", StatusCodes.Status400BadRequest);
        return JsonSerializer.Serialize(new { path = preview.Path, content = preview.Text, length = preview.Text.Length, updatedAt = preview.ModifiedAt }, JsonSerializerOptions.Web);
    }

    private string ReadFile(UserVaultProfile profile, string workspaceId, string path)
    {
        var preview = files.PreviewFile(profile, workspaceId, path);
        if (preview.Truncated || preview.Text is null)
            throw new WorkspaceAccessException("Vault file is unsupported or too large to inspect.", StatusCodes.Status400BadRequest);
        return JsonSerializer.Serialize(new
        {
            path = preview.Path,
            content = preview.Text,
            contentType = preview.ContentType,
            size = preview.Size,
            length = preview.Text.Length,
            updatedAt = preview.ModifiedAt
        }, JsonSerializerOptions.Web);
    }


    private string ListFolder(UserVaultProfile profile, string workspaceId, string? path)
    {
        var listing = files.ListDirectory(profile, workspaceId, path);
        var children = listing.Entries.Select(entry => new { name = entry.Name, path = entry.Path, kind = DescribeKind(entry), size = entry.Size, updatedAt = entry.ModifiedAt });
        return JsonSerializer.Serialize(new { path = listing.Path, children, count = listing.Entries.Count }, JsonSerializerOptions.Web);
    }

    private async Task<string> SearchAsync(UserVaultProfile profile, string workspaceId, JsonElement args, CancellationToken cancellationToken)
    {
        var query = RequiredString(args, "query");
        var maxResults = OptionalInt(args, "maxResults") ?? 20;
        var response = await files.SearchAsync(profile, workspaceId, query, maxResults, cancellationToken: cancellationToken);
        var results = response.Results.Select(result => new { path = result.Path, title = Path.GetFileNameWithoutExtension(result.Name), kind = DescribeFileKind(result.Name), snippet = result.Snippet, line = result.LineNumber, column = (int?)null, updatedAt = result.ModifiedAt });
        return JsonSerializer.Serialize(new { query, results, count = response.Results.Count }, JsonSerializerOptions.Web);
    }

    private string CreateNote(UserVaultProfile profile, string workspaceId, JsonElement args, string? projectFolder)
    {
        var path = RequiredString(args, "path", ".md");
        var content = OptionalString(args, "content") ?? string.Empty;
        var preview = projectFolder is null
            ? files.CreateMarkdownFile(profile, workspaceId, new WorkspaceFileCreateRequest(Parent(path), Path.GetFileName(path), content))
            : files.WriteTextFile(profile, workspaceId, path, content, false, out _, projectFolder);
        return JsonSerializer.Serialize(new { path = preview.Path, created = true, bytesWritten = preview.Size, length = (OptionalString(args, "content") ?? string.Empty).Length }, JsonSerializerOptions.Web);
    }

    private string WriteFile(UserVaultProfile profile, string workspaceId, JsonElement args, string? projectFolder)
    {
        var path = RequiredString(args, "path");
        var content = OptionalString(args, "content") ?? string.Empty;
        var overwrite = OptionalBool(args, "overwrite") ?? false;
        var preview = files.WriteTextFile(profile, workspaceId, path, content, overwrite, out var existed, projectFolder);
        return JsonSerializer.Serialize(new
        {
            path = preview.Path,
            created = !existed,
            overwritten = existed,
            bytesWritten = System.Text.Encoding.UTF8.GetByteCount(content),
            length = content.Length,
            contentType = preview.ContentType,
            updatedAt = preview.ModifiedAt
        }, JsonSerializerOptions.Web);
    }

    private async Task<string> AppendNoteAsync(UserVaultProfile profile, string workspaceId, JsonElement args, CancellationToken cancellationToken)
    {
        var path = RequiredString(args, "path", ".md");
        var content = OptionalString(args, "content") ?? string.Empty;
        var position = OptionalString(args, "position") ?? "end";
        if (position is not ("start" or "end")) throw new WorkspaceAccessException("position must be start or end.", StatusCodes.Status400BadRequest);
        var preview = await files.AppendTextFileAsync(profile, workspaceId, path, content, position == "start", cancellationToken);
        return JsonSerializer.Serialize(new { path = preview.Path, appended = true, position, bytesWritten = System.Text.Encoding.UTF8.GetByteCount(content), length = content.Length, updatedAt = preview.ModifiedAt }, JsonSerializerOptions.Web);
    }

    private string DeleteNote(UserVaultProfile profile, string workspaceId, string path)
    {
        var preview = files.PreviewFile(profile, workspaceId, path);
        files.DeleteEntry(profile, workspaceId, new WorkspaceEntryDeleteRequest(path));
        return JsonSerializer.Serialize(new { path, deleted = true, bytesDeleted = preview.Size }, JsonSerializerOptions.Web);
    }

    private string CreateFolder(UserVaultProfile profile, string workspaceId, string path, string? projectFolder)
    {
        var entry = files.CreateFolder(profile, workspaceId, new WorkspaceFolderCreateRequest(Parent(path), Path.GetFileName(path)), projectFolder);
        return JsonSerializer.Serialize(new { path = entry.Path, created = true }, JsonSerializerOptions.Web);
    }

    private string DeleteFolder(UserVaultProfile profile, string workspaceId, JsonElement args)
    {
        var path = RequiredString(args, "path");
        var recursive = OptionalBool(args, "recursive") ?? false;
        files.DeleteEntry(profile, workspaceId, new WorkspaceEntryDeleteRequest(path, recursive));
        return JsonSerializer.Serialize(new { path, deleted = true, recursive }, JsonSerializerOptions.Web);
    }

    private static string Parent(string path) => Path.GetDirectoryName(path.Replace('/', Path.DirectorySeparatorChar))?.Replace(Path.DirectorySeparatorChar, '/') ?? string.Empty;
    private static string DescribeKind(WorkspaceEntry entry) => entry.Kind == WorkspaceEntryKind.Directory ? "directory" : DescribeFileKind(entry.Name);
    private static string DescribeFileKind(string fileName)
        => fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase)
                ? "note"
                : "file";
    private static string RequiredString(JsonElement args, string name, string? extension = null)
    {
        var value = OptionalString(args, name)?.Trim();
        if (string.IsNullOrWhiteSpace(value)) throw new WorkspaceAccessException($"{name} is required.", StatusCodes.Status400BadRequest);
        if (extension is not null && !value.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) throw new WorkspaceAccessException($"{name} must end in {extension}.", StatusCodes.Status400BadRequest);
        return value;
    }
    private static string? OptionalString(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static int? OptionalInt(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : null;
    private static bool? OptionalBool(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
}
