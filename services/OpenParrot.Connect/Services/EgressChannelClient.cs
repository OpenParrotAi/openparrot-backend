using System.Net.Http.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Filesystem;

namespace OpenParrot.Connect.Services;

public sealed class EgressChannelClient(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    IRootedFileSystem rootedFileSystem)
{
    public async Task<EgressEmailSendResult> SendEmailAsync(EmailOutboundMessage message, CancellationToken cancellationToken)
    {
        var attachments = new List<EgressChannelAttachment>();
        if (message.AttachmentPaths is { Count: > 0 })
        {
            using var root = rootedFileSystem.OpenRoot(configuration["OpenParrot:Tools:WorkspaceRoot"] ?? "/workspace");
            foreach (var relativePath in message.AttachmentPaths)
            {
                var normalized = root.NormalizeRelativePath(relativePath);
                var entry = root.GetEntry(normalized);
                if (entry.Kind != RootedEntryKind.File || entry.Length is null or > 16 * 1024 * 1024) throw new InvalidDataException("Email attachment is unavailable or too large.");
                await using var input = root.OpenRead(normalized);
                using var buffer = new MemoryStream();
                await input.CopyToAsync(buffer, cancellationToken);
                attachments.Add(new(entry.Name, "application/octet-stream", Convert.ToBase64String(buffer.ToArray()), buffer.Length));
            }
        }
        return await PostAsync<EgressEmailSendRequest, EgressEmailSendResult>("/api/egress/channels/email/send", new(message with { AttachmentPaths = null }, attachments), cancellationToken);
    }

    public Task<EgressEmailPollResult> PollEmailAsync(string accountId, CancellationToken cancellationToken) =>
        PostAsync<EgressEmailPollRequest, EgressEmailPollResult>("/api/egress/channels/email/poll", new(accountId), cancellationToken);

    public Task<EmailFetchResult> FetchEmailAsync(EmailFetchRequest request, CancellationToken cancellationToken) =>
        PostAsync<EgressEmailFetchRequest, EmailFetchResult>("/api/egress/channels/email/fetch", new(request), cancellationToken);

    public Task<EgressEmailOperationResult> MarkEmailAsync(EmailMarkRequest request, CancellationToken cancellationToken) =>
        PostAsync<EgressEmailMarkRequest, EgressEmailOperationResult>("/api/egress/channels/email/mark", new(request), cancellationToken);

    public Task<EmailAccountTestResult> TestEmailAsync(EmailAccountSettingsUpsert request, CancellationToken cancellationToken) =>
        PostAsync<EgressEmailTestRequest, EmailAccountTestResult>("/api/egress/channels/email/test", new(request), cancellationToken);

    public Task<EgressTelegramSendResult> SendTelegramAsync(EgressTelegramSendRequest request, CancellationToken cancellationToken) =>
        PostAsync<EgressTelegramSendRequest, EgressTelegramSendResult>("/api/egress/channels/telegram/send", request, cancellationToken);
    public Task<EgressTelegramPollResult> PollTelegramAsync(string agentId, long offset, CancellationToken cancellationToken) =>
        PostAsync<EgressTelegramPollRequest, EgressTelegramPollResult>("/api/egress/channels/telegram/poll", new(agentId, offset), cancellationToken);
    public Task<EgressTelegramOperationResult> TelegramActionAsync(EgressTelegramActionRequest request, CancellationToken cancellationToken) =>
        PostAsync<EgressTelegramActionRequest, EgressTelegramOperationResult>("/api/egress/channels/telegram/action", request, cancellationToken);
    public Task<EgressTelegramOperationResult> TelegramCallbackAsync(EgressTelegramCallbackRequest request, CancellationToken cancellationToken) =>
        PostAsync<EgressTelegramCallbackRequest, EgressTelegramOperationResult>("/api/egress/channels/telegram/callback", request, cancellationToken);
    public Task<EgressTelegramOperationResult> TelegramEditAsync(EgressTelegramEditRequest request, CancellationToken cancellationToken) =>
        PostAsync<EgressTelegramEditRequest, EgressTelegramOperationResult>("/api/egress/channels/telegram/edit", request, cancellationToken);
    public Task<EgressTelegramFileResult> DownloadTelegramAsync(string agentId, string fileId, CancellationToken cancellationToken) =>
        PostAsync<EgressTelegramFileRequest, EgressTelegramFileResult>("/api/egress/channels/telegram/file", new(agentId, fileId), cancellationToken);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest request, CancellationToken cancellationToken)
    {
        var baseUrl = configuration["OpenParrot:EgressBaseUrl"] ?? throw new InvalidOperationException("OpenParrot:EgressBaseUrl is required.");
        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        using var response = await client.PostAsJsonAsync($"{baseUrl.TrimEnd('/')}{path}", request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("Egress returned an empty channel response.");
    }
}
