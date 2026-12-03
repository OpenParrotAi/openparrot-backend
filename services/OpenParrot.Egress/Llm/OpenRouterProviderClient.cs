using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Egress.Llm;

public sealed class OpenRouterProviderClient(
    IProviderOutboundClientFactory outboundClientFactory,
    IConfiguration config,
    ILogger<OpenRouterProviderClient> logger,
    ProviderConnectionScope connectionScope,
    EgressPolicyOptions policy) : ILlmProviderClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public LlmProviderKind Provider => LlmProviderKind.OpenRouter;

    public async Task<LlmTurnResult> CompleteTurnAsync(LlmTurnRequest request, CancellationToken cancellationToken)
    {
        if (TryCreateMockToolResult(request, "mock") is { } mockToolResult)
        {
            return mockToolResult;
        }

        var connection = connectionScope.Current
            ?? throw LlmProviderFailures.MissingRuntimeConnection(Provider, request.Model);
        var apiKey = connection.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw LlmProviderFailures.MissingApiKey(Provider, request.Model);
        }

        var url = connection.BaseUrl;

        var payload = new OpenRouterChatRequest(
            request.Model,
            OpenAiProviderClientAccessor.BuildMessages(request),
            request.Tools.Count == 0 ? null : OpenAiProviderClientAccessor.BuildTools(request.Tools),
            request.MaxOutputTokens);

        using var client = outboundClientFactory.CreateClient(Provider, url);
        var jsonPayload = JsonSerializer.Serialize(payload, JsonOptions);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(jsonPayload, System.Text.Encoding.UTF8, "application/json")
        };

        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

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
        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, policy.ErrorBodyBytes, cancellationToken);
            logger.LogWarning("OpenRouter turn completion failed for model {Model}: {Details}", request.Model, details);
            throw LlmProviderFailures.HttpResponse(Provider, request.Model, response.StatusCode, details);
        }

        OpenRouterResponse? dto;
        try
        {
            dto = await response.Content.ReadFromJsonAsync<OpenRouterResponse>(JsonOptions, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw LlmProviderFailures.MalformedResponse(Provider, request.Model, ex);
        }
        var message = dto?.Choices.FirstOrDefault()?.Message;
        var outputs = new List<LlmOutputItem>();

        if (!string.IsNullOrWhiteSpace(message?.Content))
        {
            outputs.Add(new TextOutput(message.Content.Trim()));
        }

        if (message?.ToolCalls is { Count: > 0 })
        {
            outputs.AddRange(message.ToolCalls
                .Where(x => x.Function is not null && !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Function.Name))
                .Select(x => new ToolCallOutput(
                    x.Id!,
                    x.Function!.Name!,
                    string.IsNullOrWhiteSpace(x.Function.Arguments) ? "{}" : x.Function.Arguments)));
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
            OutputTokens: dto?.Usage?.CompletionTokens,
            ProviderContinuationJson: message?.ToolCalls is { Count: > 0 }
                ? GetContinuationJson(message.ReasoningDetails)
                : null);
    }

    private static string? GetContinuationJson(JsonElement? reasoningDetails)
    {
        return reasoningDetails is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined }
            ? reasoningDetails.Value.GetRawText()
            : null;
    }

    private LlmTurnResult? TryCreateMockToolResult(LlmTurnRequest request, string prefix)
    {
        var configuredToolName = config["OpenParrot:Llm:OpenRouter:MockToolCall:Name"];
        if (string.IsNullOrWhiteSpace(configuredToolName))
        {
            return null;
        }

        var tool = request.Tools.FirstOrDefault(x => string.Equals(x.Name, configuredToolName, StringComparison.OrdinalIgnoreCase));
        if (tool is null)
        {
            return null;
        }

        var lastMessage = request.Messages.LastOrDefault();
        if (lastMessage?.Role == LlmMessageRole.Tool
            && string.Equals(lastMessage.Name, tool.Name, StringComparison.OrdinalIgnoreCase))
        {
            return new LlmTurnResult(
                Provider: LlmProviderKind.OpenRouter.ToString(),
                Model: request.Model,
                Output: [new TextOutput($"[OpenRouter {prefix}:{request.Model}] mock tool '{tool.Name}' completed.")],
                IsFinal: true,
                InputTokens: 16,
                OutputTokens: 32);
        }

        var triggerContains = config["OpenParrot:Llm:OpenRouter:MockToolCall:TriggerContains"];
        var echoedPrompt = request.Messages.LastOrDefault(x => x.Role == LlmMessageRole.User)?.Content
            ?? request.Messages.LastOrDefault()?.Content
            ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(triggerContains)
            && echoedPrompt.Contains(triggerContains, StringComparison.OrdinalIgnoreCase) is false)
        {
            return null;
        }

        var argumentsJson = config["OpenParrot:Llm:OpenRouter:MockToolCall:ArgumentsJson"];
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            argumentsJson = "{}";
        }

        return new LlmTurnResult(
            Provider: LlmProviderKind.OpenRouter.ToString(),
            Model: request.Model,
            Output:
            [
                new ToolCallOutput(
                    ToolCallId: $"mock_call_{Guid.NewGuid():N}",
                    ToolName: tool.Name,
                    ArgumentsJson: argumentsJson)
            ],
            IsFinal: false,
            InputTokens: 16,
            OutputTokens: 16);
    }

    private sealed record OpenRouterChatRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] IReadOnlyList<object> Messages,
        [property: JsonPropertyName("tools")] IReadOnlyList<object>? Tools,
        [property: JsonPropertyName("max_tokens")] int? MaxTokens);

    private sealed record OpenRouterResponse(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("choices")] List<OpenRouterChoice> Choices,
        [property: JsonPropertyName("usage")] OpenRouterUsage? Usage);

    private sealed record OpenRouterChoice(
        [property: JsonPropertyName("message")] OpenRouterMessage? Message);

    private sealed record OpenRouterMessage(
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls")] List<OpenRouterToolCall>? ToolCalls,
        [property: JsonPropertyName("reasoning_details")] JsonElement? ReasoningDetails);

    private sealed record OpenRouterToolCall(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("function")] OpenRouterToolFunction? Function);

    private sealed record OpenRouterToolFunction(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("arguments")] string? Arguments);

    private sealed record OpenRouterUsage(
        [property: JsonPropertyName("prompt_tokens")] int? PromptTokens,
        [property: JsonPropertyName("completion_tokens")] int? CompletionTokens);
}

internal static class OpenAiProviderClientAccessor
{
    public static IReadOnlyList<object> BuildMessages(LlmTurnRequest request)
    {
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new Dictionary<string, object?>
            {
                ["role"] = "system",
                ["content"] = request.SystemPrompt
            });
        }

        messages.AddRange(request.Messages.Select(message =>
        {
            var serialized = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["role"] = MapRole(message.Role),
                ["content"] = ResolveContent(message),
                ["tool_call_id"] = message.ToolCallId,
                ["name"] = message.Role == LlmMessageRole.Tool ? null : message.Name,
                ["tool_calls"] = message.ToolCalls?.Select(toolCall => new Dictionary<string, object?>
                {
                    ["id"] = toolCall.ToolCallId,
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object?>
                    {
                        ["name"] = toolCall.ToolName,
                        ["arguments"] = toolCall.ArgumentsJson
                    }
                }).ToArray()
            };

            if (message.Role == LlmMessageRole.Assistant
                && TryParseContinuation(message.ProviderContinuationJson) is { } continuation)
            {
                serialized["reasoning_details"] = continuation;
            }

            return serialized;
        }));

        return messages;
    }

    public static IReadOnlyList<object> BuildTools(IReadOnlyList<ToolDefinition> tools)
    {
        return tools.Select(tool => new Dictionary<string, object?>
        {
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?>
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = ParseSchema(tool.GetRequiredParametersSchema())
            }
        }).ToArray();
    }

    private static JsonElement ParseSchema(string jsonSchema)
    {
        using var document = JsonDocument.Parse(jsonSchema);
        return document.RootElement.Clone();
    }

    private static JsonElement? TryParseContinuation(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string MapRole(LlmMessageRole role)
    {
        return role switch
        {
            LlmMessageRole.System => "system",
            LlmMessageRole.User => "user",
            LlmMessageRole.Assistant => "assistant",
            LlmMessageRole.Tool => "tool",
            _ => "user"
        };
    }

    private static object? ResolveContent(LlmMessage message)
    {
        if (message.Role == LlmMessageRole.Assistant && message.ToolCalls is { Count: > 0 } && string.IsNullOrWhiteSpace(message.Content))
        {
            return null;
        }

        if (message.Role != LlmMessageRole.User || !LlmAttachmentSupport.HasAttachments(message.Attachments))
        {
            return message.Content;
        }

        var parts = new List<object>();
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            parts.Add(new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = message.Content
            });
        }

        var omitted = new List<MessageAttachment>();
        foreach (var attachment in message.Attachments!)
        {
            var base64Data = LlmAttachmentSupport.TryResolveBase64Data(attachment);
            if (string.IsNullOrWhiteSpace(base64Data))
            {
                omitted.Add(attachment);
                continue;
            }

            if (LlmAttachmentSupport.IsImage(attachment))
            {
                parts.Add(new Dictionary<string, object?>
                {
                    ["type"] = "image_url",
                    ["image_url"] = new Dictionary<string, object?>
                    {
                        ["url"] = $"data:{attachment.MediaType};base64,{base64Data}"
                    }
                });
                continue;
            }

            if (LlmAttachmentSupport.IsPdfDocument(attachment))
            {
                parts.Add(new Dictionary<string, object?>
                {
                    ["type"] = "file",
                    ["file"] = new Dictionary<string, object?>
                    {
                        ["filename"] = attachment.FileName,
                        ["file_data"] = $"data:{attachment.MediaType};base64,{base64Data}"
                    }
                });
                continue;
            }

            if (LlmAttachmentSupport.TryBuildTranscriptFallback(attachment) is { } transcriptFallback)
            {
                parts.Add(new Dictionary<string, object?>
                {
                    ["type"] = "text",
                    ["text"] = transcriptFallback
                });
                continue;
            }

            omitted.Add(attachment);
        }

        if (omitted.Count > 0)
        {
            parts.Add(new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = LlmAttachmentSupport.BuildAttachmentNotice(omitted)
            });
        }

        return parts.Count switch
        {
            0 => null,
            1 when parts[0] is Dictionary<string, object?> part
                && part.TryGetValue("type", out var type)
                && string.Equals(type as string, "text", StringComparison.Ordinal)
                && part.TryGetValue("text", out var text) => text,
            _ => parts
        };
    }
}
