using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Contracts;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Email;

public sealed class EmailFetchTool : IBuiltinTool
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly ServiceEndpoints _endpoints;
    private readonly IEmailAccountResolver _accounts;

    public EmailFetchTool(IHttpClientFactory httpClientFactory, IConfiguration config, ServiceEndpoints endpoints, IEmailAccountResolver accounts)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _endpoints = endpoints;
        _accounts = accounts;
    }

    public string Name => "email_fetch";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var accountIdArg = EmailArgumentHelpers.GetString(args, "accountId");
        var account = _accounts.ResolveForAgent(context.AgentId, accountIdArg);

        var folder = EmailArgumentHelpers.GetString(args, "folder");
        var unseenOnly = args.GetBoolOrDefault("unseenOnly", false);
        var limit = args.GetIntOrDefault("limit", 20);
        uint? sinceUid = args.TryGetElement("sinceUid", out var sinceEl) && sinceEl.ValueKind == JsonValueKind.Number
            ? (uint?)sinceEl.GetUInt32()
            : null;

        var client = _httpClientFactory.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);
        var payload = new EmailFetchRequest(context.AgentId, account.AccountId, folder, unseenOnly, limit, sinceUid);
        using var response = await client.PostAsJsonAsync($"{_endpoints.ConnectBaseUrl}/api/channels/email/fetch", payload, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"email_fetch failed ({(int)response.StatusCode}): {body}");
        }
        return body;
    }
}

public sealed class EmailSendTool : IBuiltinTool
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly ServiceEndpoints _endpoints;
    private readonly IEmailAccountResolver _accounts;
    private readonly IWorkspacePathGuard _workspaceGuard;

    public EmailSendTool(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        ServiceEndpoints endpoints,
        IEmailAccountResolver accounts,
        IWorkspacePathGuard workspaceGuard)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _endpoints = endpoints;
        _accounts = accounts;
        _workspaceGuard = workspaceGuard;
    }

    public string Name => "email_send";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var accountIdArg = EmailArgumentHelpers.GetString(args, "accountId");
        var account = _accounts.ResolveForAgent(context.AgentId, accountIdArg);

        var to = EmailArgumentHelpers.GetStringArray(args, "to");
        if (to.Count == 0)
        {
            throw new InvalidOperationException("email_send requires at least one 'to' recipient.");
        }
        var cc = EmailArgumentHelpers.GetStringArray(args, "cc");
        var subject = EmailArgumentHelpers.GetString(args, "subject") ?? string.Empty;
        var bodyText = EmailArgumentHelpers.GetString(args, "bodyText") ?? string.Empty;
        var bodyHtml = EmailArgumentHelpers.GetString(args, "bodyHtml");
        var attachmentPaths = EmailArgumentHelpers.GetStringArray(args, "attachmentPaths");
        var inReplyTo = EmailArgumentHelpers.GetString(args, "inReplyToMessageId");

        var resolvedPaths = attachmentPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => _workspaceGuard.ResolveWorkspaceRelativePath(p))
            .ToArray();

        var payload = new EmailOutboundMessage(
            AgentId: context.AgentId,
            AccountId: account.AccountId,
            To: to,
            Cc: cc.Count == 0 ? null : cc,
            Subject: subject,
            BodyText: bodyText,
            BodyHtml: bodyHtml,
            AttachmentPaths: resolvedPaths.Length == 0 ? null : resolvedPaths,
            InReplyToMessageId: inReplyTo);

        var client = _httpClientFactory.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);
        using var response = await client.PostAsJsonAsync($"{_endpoints.ConnectBaseUrl}/api/channels/email/outbound", payload, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"email_send failed ({(int)response.StatusCode}): {body}");
        }
        return body;
    }
}

public sealed class EmailMarkTool : IBuiltinTool
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly ServiceEndpoints _endpoints;
    private readonly IEmailAccountResolver _accounts;

    public EmailMarkTool(IHttpClientFactory httpClientFactory, IConfiguration config, ServiceEndpoints endpoints, IEmailAccountResolver accounts)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _endpoints = endpoints;
        _accounts = accounts;
    }

    public string Name => "email_mark";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var accountIdArg = EmailArgumentHelpers.GetString(args, "accountId");
        var account = _accounts.ResolveForAgent(context.AgentId, accountIdArg);

        if (!args.TryGetElement("imapUid", out var uidEl) || uidEl.ValueKind != JsonValueKind.Number)
        {
            throw new InvalidOperationException("email_mark requires numeric 'imapUid'.");
        }
        var imapUid = uidEl.GetUInt32();
        var read = args.GetBoolOrDefault("read", false);
        var folder = EmailArgumentHelpers.GetString(args, "folder") ?? account.Folder;

        var payload = new EmailMarkRequest(context.AgentId, account.AccountId, imapUid, folder, read);
        var client = _httpClientFactory.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);
        using var response = await client.PostAsJsonAsync($"{_endpoints.ConnectBaseUrl}/api/channels/email/mark", payload, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"email_mark failed ({(int)response.StatusCode}): {body}");
        }
        return body;
    }
}

internal static class EmailArgumentHelpers
{
    public static string? GetString(JsonArgs args, string name)
        => args.GetStringOrDefault(name);

    public static List<string> GetStringArray(JsonArgs args, string name)
    {
        if (!args.TryGetElement(name, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    result.Add(s!);
                }
            }
        }
        return result;
    }
}
