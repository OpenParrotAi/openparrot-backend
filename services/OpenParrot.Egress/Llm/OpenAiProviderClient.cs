using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Egress.Llm;

public sealed class OpenAiProviderClient(
    IProviderOutboundClientFactory outboundClientFactory,
    IConfiguration config,
    ILogger<OpenAiProviderClient> logger,
    ProviderConnectionScope connectionScope,
    EgressPolicyOptions policy) : ILlmProviderClient
{
    public LlmProviderKind Provider => LlmProviderKind.OpenAI;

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

        var payload = new OpenAiChatRequest(
            request.Model,
            BuildMessages(request),
            request.Tools.Count == 0 ? null : BuildTools(request.Tools),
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
            logger.LogWarning("OpenAI turn completion failed: {Details}", details);
            throw LlmProviderFailures.HttpResponse(Provider, request.Model, response.StatusCode, details);
        }

        OpenAiResponse? dto;
        try
        {
            dto = await response.Content.ReadFromJsonAsync<OpenAiResponse>(JsonOptions, cancellationToken);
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
            OutputTokens: dto?.Usage?.CompletionTokens);
    }

    private static IReadOnlyList<OpenAiMessageRequest> BuildMessages(LlmTurnRequest request)
    {
        var messages = new List<OpenAiMessageRequest>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new OpenAiMessageRequest("system", request.SystemPrompt));
        }

        messages.AddRange(request.Messages.Select(message => new OpenAiMessageRequest(
            Role: MapRole(message.Role),
            Content: ResolveContent(message),
            ToolCallId: message.ToolCallId,
            Name: ResolveName(message),
            ToolCalls: message.ToolCalls?.Select(toolCall => new OpenAiRequestToolCall(
                Id: toolCall.ToolCallId,
                Type: "function",
                Function: new OpenAiToolFunction(
                    Name: toolCall.ToolName,
                    Arguments: toolCall.ArgumentsJson)))
                .ToArray())));

        return messages;
    }

    private static IReadOnlyList<OpenAiToolDefinition> BuildTools(IReadOnlyList<ToolDefinition> tools)
    {
        return tools.Select(tool => new OpenAiToolDefinition(
            Type: "function",
            Function: new OpenAiFunctionDefinition(
                Name: tool.Name,
                Description: tool.Description,
                Parameters: ParseSchema(tool.GetRequiredParametersSchema()))))
            .ToArray();
    }

    private static JsonElement ParseSchema(string jsonSchema)
    {
        using var document = JsonDocument.Parse(jsonSchema);
        return document.RootElement.Clone();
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

        var parts = new List<OpenAiContentPart>();
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            parts.Add(OpenAiContentPart.FromText(message.Content));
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
                parts.Add(OpenAiContentPart.FromImageUrl($"data:{attachment.MediaType};base64,{base64Data}"));
                continue;
            }

            if (LlmAttachmentSupport.IsAudio(attachment) && LlmAttachmentSupport.TryGetOpenAiAudioFormat(attachment) is { } format)
            {
                parts.Add(OpenAiContentPart.FromInputAudio(base64Data, format));
                continue;
            }

            if (LlmAttachmentSupport.TryBuildTranscriptFallback(attachment) is { } transcriptFallback)
            {
                parts.Add(OpenAiContentPart.FromText(transcriptFallback));
                continue;
            }

            omitted.Add(attachment);
        }

        if (omitted.Count > 0)
        {
            parts.Add(OpenAiContentPart.FromText(LlmAttachmentSupport.BuildAttachmentNotice(omitted)));
        }

        return parts.Count switch
        {
            0 => null,
            1 when parts[0].Text is not null && parts[0].ImageUrl is null && parts[0].InputAudio is null => parts[0].Text,
            _ => parts
        };
    }

    private static string? ResolveName(LlmMessage message)
    {
        return message.Role == LlmMessageRole.Tool
            ? null
            : message.Name;
    }

    private LlmTurnResult? TryCreateMockToolResult(LlmTurnRequest request, string prefix)
    {
        var configuredToolName = config["OpenParrot:Llm:OpenAI:MockToolCall:Name"];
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
                Provider: LlmProviderKind.OpenAI.ToString(),
                Model: request.Model,
                Output: [new TextOutput($"[OpenAI {prefix}:{request.Model}] mock tool '{tool.Name}' completed.")],
                IsFinal: true,
                InputTokens: 16,
                OutputTokens: 32);
        }

        var triggerContains = config["OpenParrot:Llm:OpenAI:MockToolCall:TriggerContains"];
        var echoedPrompt = request.Messages.LastOrDefault(x => x.Role == LlmMessageRole.User)?.Content
            ?? request.Messages.LastOrDefault()?.Content
            ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(triggerContains)
            && echoedPrompt.Contains(triggerContains, StringComparison.OrdinalIgnoreCase) is false)
        {
            return null;
        }

        var argumentsJson = config["OpenParrot:Llm:OpenAI:MockToolCall:ArgumentsJson"];
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            argumentsJson = "{}";
        }

        return new LlmTurnResult(
            Provider: LlmProviderKind.OpenAI.ToString(),
            Model: request.Model,
            Output:
            [
                new ToolCallOutput(
                    ToolCallId: $"mock_call_{Guid.NewGuid():N}",
                    ToolName: tool.Name,
                    ArgumentsJson: argumentsJson)
            ],
            IsFinal: false,
            InputTokens: Math.Max(1, echoedPrompt.Length / 4),
            OutputTokens: 24);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record OpenAiChatRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] IReadOnlyList<OpenAiMessageRequest> Messages,
        [property: JsonPropertyName("tools")] IReadOnlyList<OpenAiToolDefinition>? Tools,
        [property: JsonPropertyName("max_tokens")] int? MaxTokens);

    private sealed record OpenAiMessageRequest(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] object? Content,
        [property: JsonPropertyName("tool_call_id")] string? ToolCallId = null,
        [property: JsonPropertyName("name")] string? Name = null,
        [property: JsonPropertyName("tool_calls")] IReadOnlyList<OpenAiRequestToolCall>? ToolCalls = null);

    private sealed record OpenAiContentPart(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string? Text = null,
        [property: JsonPropertyName("image_url")] OpenAiImageUrlPayload? ImageUrl = null,
        [property: JsonPropertyName("input_audio")] OpenAiInputAudioPayload? InputAudio = null)
    {
        public static OpenAiContentPart FromText(string text) => new("text", Text: text);

        public static OpenAiContentPart FromImageUrl(string url) =>
            new("image_url", ImageUrl: new OpenAiImageUrlPayload(url));

        public static OpenAiContentPart FromInputAudio(string data, string format) =>
            new("input_audio", InputAudio: new OpenAiInputAudioPayload(data, format));
    }

    private sealed record OpenAiImageUrlPayload(
        [property: JsonPropertyName("url")] string Url);

    private sealed record OpenAiInputAudioPayload(
        [property: JsonPropertyName("data")] string Data,
        [property: JsonPropertyName("format")] string Format);

    private sealed record OpenAiRequestToolCall(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("function")] OpenAiToolFunction Function);

    private sealed record OpenAiToolDefinition(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("function")] OpenAiFunctionDefinition Function);

    private sealed record OpenAiFunctionDefinition(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("parameters")] JsonElement Parameters);

    private sealed record OpenAiResponse(
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("choices")] List<OpenAiChoice> Choices,
        [property: JsonPropertyName("usage")] OpenAiUsage? Usage);

    private sealed record OpenAiChoice(
        [property: JsonPropertyName("message")] OpenAiMessage? Message);

    private sealed record OpenAiMessage(
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls")] List<OpenAiToolCall>? ToolCalls);

    private sealed record OpenAiToolCall(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("function")] OpenAiToolFunction? Function);

    private sealed record OpenAiToolFunction(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("arguments")] string? Arguments);

    private sealed record OpenAiUsage(
        [property: JsonPropertyName("prompt_tokens")] int? PromptTokens,
        [property: JsonPropertyName("completion_tokens")] int? CompletionTokens);
}
