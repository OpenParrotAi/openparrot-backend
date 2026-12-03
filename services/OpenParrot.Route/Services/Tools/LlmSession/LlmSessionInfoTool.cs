using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Services.Tools.LlmSession;

public sealed class LlmSessionInfoTool : IBuiltinTool
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ServiceEndpoints _endpoints;

    public LlmSessionInfoTool(IHttpClientFactory httpClientFactory, ServiceEndpoints endpoints)
    {
        _httpClientFactory = httpClientFactory;
        _endpoints = endpoints;
    }

    public string Name => "llm_session_info";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var userId = context.UserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException("Current session user is required for llm_session_info.");
        }

        var client = _httpClientFactory.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);
        using var response = await client.GetAsync(
            $"{_endpoints.ConnectBaseUrl}/api/sessions/{Uri.EscapeDataString(context.AgentId)}/runtime-info?userId={Uri.EscapeDataString(userId)}&channel={Uri.EscapeDataString(context.Channel.ToString())}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            var fallback = new SessionRuntimeInfo(
                AgentId: context.AgentId,
                UserId: userId,
                Channel: context.Channel,
                RunId: null,
                Provider: context.AgentConfig.Provider.ToString(),
                Model: context.AgentConfig.Model,
                InputTokens: null,
                OutputTokens: null,
                TotalTokens: null,
                ObservedAt: null,
                ContextWindowTokens: LlmModelMetadataRegistry.GetContextWindowTokens(context.AgentConfig.Provider, context.AgentConfig.Model));

            return Serialize(fallback);
        }

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Session runtime info failed: {details}");
        }

        var info = await response.Content.ReadFromJsonAsync<SessionRuntimeInfo>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Session runtime info response was empty.");

        return Serialize(info with
        {
            Provider = string.IsNullOrWhiteSpace(info.Provider) ? context.AgentConfig.Provider.ToString() : info.Provider,
            Model = string.IsNullOrWhiteSpace(info.Model) ? context.AgentConfig.Model : info.Model,
            ContextWindowTokens = info.ContextWindowTokens
                ?? LlmModelMetadataRegistry.GetContextWindowTokens(info.Provider, info.Model)
                ?? LlmModelMetadataRegistry.GetContextWindowTokens(context.AgentConfig.Provider, context.AgentConfig.Model)
        });
    }

    private static string Serialize(SessionRuntimeInfo info)
    {
        return JsonSerializer.Serialize(new
        {
            agentId = info.AgentId,
            userId = info.UserId,
            channel = info.Channel,
            runId = info.RunId,
            provider = info.Provider,
            model = info.Model,
            inputTokens = info.InputTokens,
            outputTokens = info.OutputTokens,
            totalTokens = info.TotalTokens,
            observedAt = info.ObservedAt,
            contextWindowTokens = info.ContextWindowTokens
        }, JsonOptionsSource.Web);
    }
}
