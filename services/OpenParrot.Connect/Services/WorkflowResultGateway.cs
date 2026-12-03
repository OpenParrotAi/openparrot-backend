using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services;

/// <summary>Connect-side adapter for the virtual, Route-owned workflow result workspace.</summary>
public sealed class WorkflowResultGatewayException(string message, int statusCode, Exception? innerException = null)
    : Exception(message, innerException)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class WorkflowResultGateway(
    IHttpClientFactory clients,
    IConfiguration config,
    ILogger<WorkflowResultGateway> logger)
{
    public async Task<WorkspaceDirectoryListing?> ListDirectoryAsync(string userId, string? path, CancellationToken cancellationToken)
    {
        var url = $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/workflow-results/entries?userId={Uri.EscapeDataString(userId)}&path={Uri.EscapeDataString(path ?? string.Empty)}";
        return await GetAsync<WorkspaceDirectoryListing>(url, cancellationToken);
    }

    public async Task<WorkspaceFileDownload?> DownloadAsync(string userId, string path, CancellationToken ct)
    {
        var url = $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/workflow-results/download?userId={Uri.EscapeDataString(userId)}&path={Uri.EscapeDataString(path)}";
        var client = ForwardingHelpers.CreateInternalClient(clients, config);
        HttpResponseMessage response;
        try { response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException ex) { throw new WorkflowResultGatewayException("The workflow result service is temporarily unavailable.", 503, ex); }
        using (response)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
                throw new WorkflowResultGatewayException("The workflow result download failed.", (int)response.StatusCode);
            try
            {
                if (response.Content.Headers.ContentLength > WorkspaceDownloads.MaxBytes) throw new WorkspaceDownloadLimitException();
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                return new(WorkspaceDownloads.SafeName(path), await WorkspaceDownloads.ReadAsync(stream, ct));
            }
            catch (WorkspaceDownloadLimitException ex) { throw new WorkflowResultGatewayException(ex.Message, 413, ex); }
        }
    }

    public async Task<WorkspaceFilePreview?> PreviewAsync(string userId, string path, CancellationToken cancellationToken)
    {
        var url = $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/workflow-results/preview?userId={Uri.EscapeDataString(userId)}&path={Uri.EscapeDataString(path)}";
        return await GetAsync<WorkspaceFilePreview>(url, cancellationToken);
    }

    public Task<WorkspaceFolderListResponse?> ListFoldersAsync(string userId, string path, string? query, int? maxResults, CancellationToken cancellationToken)
        => GetAsync<WorkspaceFolderListResponse>(
            $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/workflow-results/folders?userId={Uri.EscapeDataString(userId)}&path={Uri.EscapeDataString(path)}&query={Uri.EscapeDataString(query ?? string.Empty)}&maxResults={Math.Clamp(maxResults ?? 500, 1, 1000)}",
            cancellationToken);

    public Task<WorkspaceSearchResponse?> SearchAsync(string userId, string query, string? path, int? maxResults, CancellationToken cancellationToken)
        => GetAsync<WorkspaceSearchResponse>(
            $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/workflow-results/search?userId={Uri.EscapeDataString(userId)}&query={Uri.EscapeDataString(query)}&path={Uri.EscapeDataString(path ?? string.Empty)}&maxResults={Math.Clamp(maxResults ?? 20, 1, 50)}",
            cancellationToken);

    public Task<WorkspaceFilePreview> SaveAsync(string userId, WorkspaceFileSaveRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceFilePreview>(HttpMethod.Put, userId, "files", request, cancellationToken);

    public Task<WorkspaceFilePreview> CreateFileAsync(string userId, WorkspaceFileCreateRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceFilePreview>(HttpMethod.Post, userId, "files", request, cancellationToken);

    public Task<WorkspaceEntry> CreateFolderAsync(string userId, WorkspaceFolderCreateRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceEntry>(HttpMethod.Post, userId, "folders", request, cancellationToken);

    public Task<WorkspaceEntry> RenameAsync(string userId, WorkspaceEntryRenameRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceEntry>(HttpMethod.Patch, userId, "entries", request, cancellationToken);

    public Task<WorkspaceEntry> MoveAsync(string userId, WorkspaceEntryMoveRequest request, CancellationToken cancellationToken)
        => SendAsync<WorkspaceEntry>(HttpMethod.Post, userId, "entries/move", request, cancellationToken);

    public async Task DeleteEntryAsync(string userId, WorkspaceEntryDeleteRequest request, CancellationToken cancellationToken)
        => await SendAsync<object>(HttpMethod.Delete, userId, "entries", request, cancellationToken, allowEmpty: true);

    private async Task<T> SendAsync<T>(HttpMethod method, string userId, string suffix, object body, CancellationToken cancellationToken, bool allowEmpty = false)
    {
        var url = $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/workflow-results/{suffix}?userId={Uri.EscapeDataString(userId)}";
        var client = ForwardingHelpers.CreateInternalClient(clients, config);
        using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, cancellationToken); }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "The Route workflow-result service could not be reached.");
            throw new WorkflowResultGatewayException("The workflow result service is temporarily unavailable.", StatusCodes.Status503ServiceUnavailable, ex);
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var message = await ReadErrorAsync(response, cancellationToken);
                throw new WorkflowResultGatewayException(message, (int)response.StatusCode);
            }
            if (allowEmpty && response.Content.Headers.ContentLength is 0 or null) return default!;
            try
            {
                return await response.Content.ReadFromJsonAsync<T>(ForwardingHelpers.CreateSessionJsonOptions(), cancellationToken)
                    ?? throw new WorkflowResultGatewayException("The workflow result service returned an invalid response.", StatusCodes.Status502BadGateway);
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "The Route workflow-result service returned an invalid response.");
                throw new WorkflowResultGatewayException(
                    "The workflow result service returned an invalid response.", StatusCodes.Status502BadGateway, ex);
            }
        }
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var error = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            if (error.ValueKind == JsonValueKind.Object
                && (error.TryGetProperty("error", out var value) || error.TryGetProperty("detail", out value)))
                return value.GetString() ?? "The workflow result request failed.";
        }
        catch (JsonException) { }
        return "The workflow result request failed.";
    }

    private async Task<T?> GetAsync<T>(string url, CancellationToken cancellationToken)
    {
        var client = ForwardingHelpers.CreateInternalClient(clients, config);
        HttpResponseMessage response;
        try
        {
            response = await client.GetAsync(url, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "The Route workflow-result service could not be reached.");
            throw new WorkflowResultGatewayException(
                "The workflow result service is temporarily unavailable.",
                StatusCodes.Status503ServiceUnavailable,
                ex);
        }

        using (response)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return default;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "The Route workflow-result service returned status {StatusCode}.",
                    (int)response.StatusCode);
                if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict)
                    throw new WorkflowResultGatewayException(await ReadErrorAsync(response, cancellationToken), (int)response.StatusCode);
                throw new WorkflowResultGatewayException(
                    "The workflow result service rejected the internal request.",
                    StatusCodes.Status502BadGateway);
            }

            try
            {
                return await response.Content.ReadFromJsonAsync<T>(
                    ForwardingHelpers.CreateSessionJsonOptions(),
                    cancellationToken);
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "The Route workflow-result service returned an invalid response.");
                throw new WorkflowResultGatewayException(
                    "The workflow result service returned an invalid response.",
                    StatusCodes.Status502BadGateway,
                    ex);
            }
        }
    }
}
