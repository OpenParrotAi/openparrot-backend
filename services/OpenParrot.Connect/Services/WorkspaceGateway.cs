using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services;

/// <summary>
/// The only Connect adapter allowed to access managed workspace content. The
/// delegated-token handler binds every request to the current user and the
/// immutable workspace resource encoded in the URL.
/// </summary>
public sealed class WorkspaceGateway(IConfiguration configuration, IHttpClientFactory clients)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public Task ProvisionAsync(string userId, string workspaceId, CancellationToken cancellationToken)
        => SendIdempotentNoContentAsync(
            HttpMethod.Put,
            $"{BasePath(userId, workspaceId)}/staging",
            cancellationToken);

    public Task DeleteStagingAsync(string userId, string workspaceId, CancellationToken cancellationToken)
        => SendIdempotentNoContentAsync(
            HttpMethod.Delete,
            $"{BasePath(userId, workspaceId)}/staging",
            cancellationToken);

    public Task<UserVaultProbeResult> ProbeAsync(string userId, string workspaceId, CancellationToken cancellationToken)
        => GetAsync<UserVaultProbeResult>($"{BasePath(userId, workspaceId)}/probe", cancellationToken);

    public Task DeleteWorkspaceAsync(string userId, string workspaceId, CancellationToken cancellationToken)
        => SendNoContentAsync(HttpMethod.Delete, BasePath(userId, workspaceId), null, cancellationToken);

    public Task<WorkspaceDirectoryListing> ListDirectoryAsync(string userId, string workspaceId, string? path, CancellationToken cancellationToken)
        => GetAsync<WorkspaceDirectoryListing>(AppendQuery($"{BasePath(userId, workspaceId)}/entries", ("path", path)), cancellationToken);

    public async Task<WorkspaceFileDownload> DownloadAsync(string userId, string workspaceId, string path, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await client.GetAsync(BuildUrl(AppendQuery($"{BasePath(userId, workspaceId)}/download", ("path", path))), HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(response, ct);
        try
        {
            if (response.Content.Headers.ContentLength > WorkspaceDownloads.MaxBytes) throw new WorkspaceDownloadLimitException();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return new(WorkspaceDownloads.SafeName(path), await WorkspaceDownloads.ReadAsync(stream, ct));
        }
        catch (WorkspaceDownloadLimitException ex) { throw new WorkspaceAccessException(ex.Message, StatusCodes.Status413PayloadTooLarge); }
    }

    public Task<WorkspaceFilePreview> PreviewAsync(string userId, string workspaceId, string path, CancellationToken cancellationToken)
        => GetAsync<WorkspaceFilePreview>(AppendQuery($"{BasePath(userId, workspaceId)}/preview", ("path", path)), cancellationToken);

    public Task<WorkspaceSearchResponse> SearchAsync(string userId, string workspaceId, string query, string? path, int? maxResults, CancellationToken cancellationToken)
        => GetAsync<WorkspaceSearchResponse>(AppendQuery($"{BasePath(userId, workspaceId)}/search", ("query", query), ("path", path), ("maxResults", maxResults?.ToString())), cancellationToken);

    public Task<WorkspaceFolderListResponse> ListFoldersAsync(string userId, string workspaceId, string? path, string? query, int? maxResults, CancellationToken cancellationToken)
        => GetAsync<WorkspaceFolderListResponse>(AppendQuery($"{BasePath(userId, workspaceId)}/folders", ("path", path), ("query", query), ("maxResults", maxResults?.ToString())), cancellationToken);

    public Task<WorkspaceFilePreview> SaveAsync(string userId, string workspaceId, WorkspaceFileSaveRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceFileSaveRequest, WorkspaceFilePreview>(HttpMethod.Put, $"{BasePath(userId, workspaceId)}/files", request, cancellationToken);

    public Task<WorkspaceFilePreview> CreateFileAsync(string userId, string workspaceId, WorkspaceFileCreateRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceFileCreateRequest, WorkspaceFilePreview>(HttpMethod.Post, $"{BasePath(userId, workspaceId)}/files", request, cancellationToken);

    public Task<WorkspaceEntry> CreateFolderAsync(string userId, string workspaceId, WorkspaceFolderCreateRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceFolderCreateRequest, WorkspaceEntry>(HttpMethod.Post, $"{BasePath(userId, workspaceId)}/folders", request, cancellationToken);

    public Task<WorkspaceEntry> MoveAsync(string userId, string workspaceId, WorkspaceEntryMoveRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceEntryMoveRequest, WorkspaceEntry>(HttpMethod.Post, $"{BasePath(userId, workspaceId)}/entries/move", request, cancellationToken);

    public Task<WorkspaceEntry> RenameAsync(string userId, string workspaceId, WorkspaceEntryRenameRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceEntryRenameRequest, WorkspaceEntry>(HttpMethod.Post, $"{BasePath(userId, workspaceId)}/entries/rename", request, cancellationToken);

    public Task DeleteEntryAsync(string userId, string workspaceId, WorkspaceEntryDeleteRequest request, CancellationToken cancellationToken)
        => SendNoContentAsync(HttpMethod.Delete, $"{BasePath(userId, workspaceId)}/entries", request, cancellationToken);

    public Task<WorkspaceFilePreview> ImportMarkdownAsync(string userId, string workspaceId, WorkspaceMarkdownImportRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceMarkdownImportRequest, WorkspaceFilePreview>(HttpMethod.Post, $"{BasePath(userId, workspaceId)}/imports/markdown", request, cancellationToken);

    public Task<WorkspacePicturePage> PicturesAsync(string userId, string workspaceId, string? query, string[] tags, int offset, int limit, CancellationToken ct)
        => GetAsync<WorkspacePicturePage>(AppendQuery($"{BasePath(userId, workspaceId)}/pictures", ("query", query), ("offset", offset.ToString()), ("limit", limit.ToString()))
            + string.Concat(tags.Select(tag => "&tag=" + Uri.EscapeDataString(tag))), ct);
    public Task<string[]> PictureTagsAsync(string userId, string workspaceId, CancellationToken ct)
        => GetAsync<string[]>($"{BasePath(userId, workspaceId)}/pictures/tags", ct);
    public Task<WorkspacePicture> UploadPictureAsync(string userId, string workspaceId, WorkspacePictureUpload request, CancellationToken ct)
        => SendAsync<WorkspacePictureUpload, WorkspacePicture>(HttpMethod.Post, $"{BasePath(userId, workspaceId)}/pictures", request, ct);
    public Task<WorkspacePicture> UpdatePictureTagsAsync(string userId, string workspaceId, string name, WorkspacePictureTags request, CancellationToken ct)
        => SendAsync<WorkspacePictureTags, WorkspacePicture>(HttpMethod.Put, $"{BasePath(userId, workspaceId)}/pictures/{Uri.EscapeDataString(name)}/tags", request, ct);
    public Task DeletePictureAsync(string userId, string workspaceId, string name, CancellationToken ct)
        => SendNoContentAsync(HttpMethod.Delete, $"{BasePath(userId, workspaceId)}/pictures/{Uri.EscapeDataString(name)}", null, ct);
    public async Task<WorkspacePictureContent> ReadPictureAsync(string userId, string workspaceId, string name, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await client.GetAsync(BuildUrl($"{BasePath(userId, workspaceId)}/pictures/{Uri.EscapeDataString(name)}"), HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(response, ct);
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + count > WorkspaceFileService.MaxPictureBytes) throw new WorkspaceAccessException("Picture is too large.", 413);
            output.Write(buffer, 0, count);
        }
        return new(response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream", output.ToArray());
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        using var response = await client.GetAsync(BuildUrl(path), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new WorkspaceAccessException("Workspace returned an empty response.", StatusCodes.Status502BadGateway);
    }

    private async Task<TResponse> SendAsync<TRequest, TResponse>(HttpMethod method, string path, TRequest request, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        using var message = new HttpRequestMessage(method, BuildUrl(path))
        {
            Content = JsonContent.Create(request, options: JsonOptions)
        };
        using var response = await client.SendAsync(message, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken)
            ?? throw new WorkspaceAccessException("Workspace returned an empty response.", StatusCodes.Status502BadGateway);
    }

    private async Task SendNoContentAsync<TRequest>(HttpMethod method, string path, TRequest? request, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        using var message = new HttpRequestMessage(method, BuildUrl(path));
        if (request is not null)
        {
            message.Content = JsonContent.Create(request, options: JsonOptions);
        }
        using var response = await client.SendAsync(message, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private Task SendNoContentAsync(HttpMethod method, string path, object? request, CancellationToken cancellationToken)
        => SendNoContentAsync<object>(method, path, request, cancellationToken);

    private async Task SendIdempotentNoContentAsync(
        HttpMethod method,
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            await SendNoContentAsync(method, path, null, cancellationToken);
        }
        catch (HttpRequestException)
        {
            await SendNoContentAsync(method, path, null, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await SendNoContentAsync(method, path, null, cancellationToken);
        }
    }

    private HttpClient CreateClient() => clients.CreateClient(OpenParrotSecurity.InternalClientName);

    private string BuildUrl(string path)
    {
        var baseUrl = configuration["OpenParrot:WorkspaceBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new WorkspaceAccessException("Workspace service is required for managed content.", StatusCodes.Status503ServiceUnavailable);
        }
        return $"{baseUrl.TrimEnd('/')}{path}";
    }

    private static string BasePath(string userId, string workspaceId)
    {
        if (!Guid.TryParse(workspaceId, out var parsed))
        {
            throw new WorkspaceAccessException("Workspace ID must be an immutable UUID.", StatusCodes.Status400BadRequest);
        }
        return $"/api/workspace/users/{Uri.EscapeDataString(userId)}/workspaces/{parsed:D}";
    }

    private static string AppendQuery(string path, params (string Name, string? Value)[] values)
    {
        var query = values
            .Where(static item => !string.IsNullOrWhiteSpace(item.Value))
            .Select(static item => $"{Uri.EscapeDataString(item.Name)}={Uri.EscapeDataString(item.Value!)}");
        var encoded = string.Join('&', query);
        return encoded.Length == 0 ? path : $"{path}?{encoded}";
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var detail = await response.Content.ReadAsStringAsync(cancellationToken);
        var status = response.StatusCode switch
        {
            HttpStatusCode.BadRequest => StatusCodes.Status400BadRequest,
            HttpStatusCode.Forbidden => StatusCodes.Status403Forbidden,
            HttpStatusCode.NotFound => StatusCodes.Status404NotFound,
            HttpStatusCode.Conflict => StatusCodes.Status409Conflict,
            HttpStatusCode.RequestEntityTooLarge => StatusCodes.Status413PayloadTooLarge,
            _ => StatusCodes.Status502BadGateway
        };
        throw new WorkspaceAccessException(
            string.IsNullOrWhiteSpace(detail) ? "Workspace request failed." : detail,
            status);
    }
}
