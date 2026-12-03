using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Egress.Llm;

public sealed class LMStudioProviderClient(
    IProviderOutboundClientFactory outboundClientFactory,
    IConfiguration config,
    ILogger<LMStudioProviderClient> logger,
    ProviderConnectionScope connectionScope,
    EgressPolicyOptions policy) : ILlmProviderClient
{
    public LlmProviderKind Provider => LlmProviderKind.LMStudio;

    public async Task<LlmTurnResult> CompleteTurnAsync(LlmTurnRequest request, CancellationToken cancellationToken)
    {
        var connection = connectionScope.Current
            ?? throw LlmProviderFailures.MissingRuntimeConnection(Provider, request.Model);
        var url = LocalProviderEndpointResolver.ResolveLmStudioChat(connection.BaseUrl);
        var payload = new LMStudioChatRequest(
            request.Model,
            OpenAiProviderClientAccessor.BuildMessages(request),
            request.Tools.Count == 0 ? null : OpenAiProviderClientAccessor.BuildTools(request.Tools),
            request.MaxOutputTokens);

        using var client = outboundClientFactory.CreateClient(Provider, url);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(connection.ApiKey))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);
        }

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(httpRequest, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw LlmHttpClientPolicy.CreateTimeoutException(Provider, request.Model, config, ex);
        }
        catch (HttpRequestException ex)
        {
            throw LlmProviderFailures.Transport(Provider, request.Model, ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var details = await HttpFailureSanitizer.DescribeAsync(response, policy.ErrorBodyBytes, cancellationToken);
                logger.LogWarning("LM Studio turn completion failed: {Details}", details);
                throw LlmProviderFailures.HttpResponse(Provider, request.Model, response.StatusCode, details);
            }

            LMStudioResponse? dto;
            try
            {
                dto = await response.Content.ReadFromJsonAsync<LMStudioResponse>(JsonOptions, cancellationToken);
            }
            catch (JsonException ex)
            {
                throw LlmProviderFailures.MalformedResponse(Provider, request.Model, ex);
            }

            var message = dto?.Choices?.FirstOrDefault()?.Message;
            var outputs = new List<LlmOutputItem>();
            if (!string.IsNullOrWhiteSpace(message?.Content))
            {
                outputs.Add(new TextOutput(message.Content.Trim()));
            }
            if (message?.ToolCalls is { Count: > 0 })
            {
                outputs.AddRange(message.ToolCalls
                    .Where(toolCall => toolCall.Function is not null
                        && !string.IsNullOrWhiteSpace(toolCall.Id)
                        && !string.IsNullOrWhiteSpace(toolCall.Function.Name))
                    .Select(toolCall => new ToolCallOutput(
                        toolCall.Id!,
                        toolCall.Function!.Name!,
                        string.IsNullOrWhiteSpace(toolCall.Function.Arguments) ? "{}" : toolCall.Function.Arguments)));
            }
            if (outputs.Count == 0)
            {
                throw LlmProviderFailures.EmptyResponse(Provider, request.Model);
            }

            return new LlmTurnResult(
                Provider: Provider.ToString(),
                Model: dto?.Model ?? request.Model,
                Output: outputs,
                IsFinal: message?.ToolCalls is not { Count: > 0 },
                InputTokens: dto?.Usage?.PromptTokens,
                OutputTokens: dto?.Usage?.CompletionTokens);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record LMStudioChatRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] IReadOnlyList<object> Messages,
        [property: JsonPropertyName("tools")] IReadOnlyList<object>? Tools,
        [property: JsonPropertyName("max_tokens")] int? MaxTokens);

    private sealed record LMStudioResponse(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("choices")] List<LMStudioChoice>? Choices,
        [property: JsonPropertyName("usage")] LMStudioUsage? Usage);

    private sealed record LMStudioChoice(
        [property: JsonPropertyName("message")] LMStudioMessage? Message);

    private sealed record LMStudioMessage(
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls")] List<LMStudioToolCall>? ToolCalls);

    private sealed record LMStudioToolCall(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("function")] LMStudioToolFunction? Function);

    private sealed record LMStudioToolFunction(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("arguments")] string? Arguments);

    private sealed record LMStudioUsage(
        [property: JsonPropertyName("prompt_tokens")] int? PromptTokens,
        [property: JsonPropertyName("completion_tokens")] int? CompletionTokens);
}
