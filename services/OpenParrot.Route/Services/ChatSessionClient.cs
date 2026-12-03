using System.Net.Http.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

public sealed class ChatSessionClient(IHttpClientFactory clients, IConfiguration config)
{
    public async Task<AgentRequest> ResolveAsync(AgentRequest request, CancellationToken ct)
    {
        if (request.Channel != ChannelKind.App && request.ChatSessionId is null) return request;
        var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var owner = request.DelegationOwnerAgentId ?? request.AgentId;
        var url = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/') + $"/api/agents/{Uri.EscapeDataString(owner)}/chat-sessions/resolve";
        using var response = await client.PostAsJsonAsync(url, new ChatSessionResolve(request.UserId, request.Channel, request.ChatSessionId, true), ct);
        if (!response.IsSuccessStatusCode) throw new BadHttpRequestException("Chat session is unavailable.", (int)response.StatusCode);
        var resolved = await response.Content.ReadFromJsonAsync<ResolvedChat>(ct) ?? throw new InvalidOperationException("Missing chat session response.");
        return request with { ChatSessionId = resolved.ChatSessionId };
    }
    public async Task CompleteSuspendedRunAsync(string runId, CancellationToken ct)
    {
        var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var url = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/') + $"/api/runs/{Uri.EscapeDataString(runId)}";
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        var run = await client.GetFromJsonAsync<Run>(url, options, ct);
        if (run?.Status is not (RunStatus.WaitingForInput or RunStatus.WaitingForTool)) return;
        using var response = await client.PutAsJsonAsync(url, new RunUpdate(RunStatus.Completed, CompletedAt: DateTimeOffset.UtcNow), ct);
        response.EnsureSuccessStatusCode();
    }

    private sealed record ResolvedChat(string ChatSessionId);
}
