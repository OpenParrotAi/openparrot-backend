using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services.Tools.LlmSession;

public sealed class SessionRestartTool : IBuiltinTool
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ServiceEndpoints _endpoints;

    public SessionRestartTool(IHttpClientFactory httpClientFactory, ServiceEndpoints endpoints)
    {
        _httpClientFactory = httpClientFactory;
        _endpoints = endpoints;
    }

    public string Name => "session_restart";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var userId = context.UserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException("Current session user is required for session_restart.");
        }

        var client = _httpClientFactory.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);
        using var response = await client.DeleteAsync(
            $"{_endpoints.ConnectBaseUrl}/api/sessions/{Uri.EscapeDataString(context.AgentId)}/messages?userId={Uri.EscapeDataString(userId)}&channel={Uri.EscapeDataString(context.Channel.ToString())}{ChatSessionQuery.For(context.ChatSessionId)}",
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Session restart failed: {details}");
        }

        var cleared = await response.Content.ReadFromJsonAsync<SessionClearResult>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Session restart response was empty.");

        return JsonSerializer.Serialize(new
        {
            agentId = cleared.AgentId,
            userId = cleared.UserId,
            channel = cleared.Channel,
            deletedMessageCount = cleared.DeletedMessageCount,
            clearedAt = cleared.ClearedAt,
            message = "Session cleared. The next user message will start fresh with the latest system prompt, tools, and skills."
        });
    }
}
