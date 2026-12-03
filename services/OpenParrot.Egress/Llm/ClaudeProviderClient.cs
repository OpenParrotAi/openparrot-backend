using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Egress.Llm;

public sealed class ClaudeProviderClient(
    IProviderOutboundClientFactory outboundClientFactory,
    ILogger<ClaudeProviderClient> logger,
    IConfiguration config,
    ProviderConnectionScope connectionScope,
    EgressPolicyOptions policy) : ILlmProviderClient
{
    public LlmProviderKind Provider => LlmProviderKind.Claude;

    public async Task<LlmTurnResult> CompleteTurnAsync(LlmTurnRequest request, CancellationToken cancellationToken)
    {
        var connection = connectionScope.Current
            ?? throw LlmProviderFailures.MissingRuntimeConnection(Provider, request.Model);
        var apiKey = connection.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw LlmProviderFailures.MissingApiKey(Provider, request.Model);
        }

        var url = connection.BaseUrl;

        var payload = new ClaudeRequest(
            Model: request.Model,
            MaxTokens: request.MaxOutputTokens ?? 512,
            System: string.IsNullOrWhiteSpace(request.SystemPrompt) ? null : request.SystemPrompt,
            Messages: BuildMessages(request.Messages),
            Tools: request.Tools.Count == 0 ? null : BuildTools(request.Tools));

        using var client = outboundClientFactory.CreateClient(Provider, url);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
        httpRequest.Headers.Add("x-api-key", apiKey);
        httpRequest.Headers.Add("anthropic-version", "2023-06-01");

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
            logger.LogWarning("Claude turn completion failed: {Details}", details);
            throw LlmProviderFailures.HttpResponse(Provider, request.Model, response.StatusCode, details);
        }

        ClaudeResponse? dto;
        try
        {
            dto = await response.Content.ReadFromJsonAsync<ClaudeResponse>(JsonOptions, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw LlmProviderFailures.MalformedResponse(Provider, request.Model, ex);
        }
        var outputs = new List<LlmOutputItem>();

        if (dto?.Content is { Count: > 0 })
        {
            foreach (var block in dto.Content)
            {
                if (string.Equals(block.Type, "text", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(block.Text))
                {
                    outputs.Add(new TextOutput(block.Text.Trim()));
                }

                if (string.Equals(block.Type, "tool_use", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(block.Id)
                    && !string.IsNullOrWhiteSpace(block.Name))
                {
                    outputs.Add(new ToolCallOutput(
                        block.Id!,
                        block.Name!,
                        block.Input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "{}" : block.Input.GetRawText()));
                }
            }
        }

        if (outputs.Count == 0)
        {
            throw LlmProviderFailures.EmptyResponse(Provider, request.Model);
        }

        return new LlmTurnResult(
            Provider: Provider.ToString(),
            Model: dto?.Model ?? request.Model,
            Output: outputs,
            IsFinal: outputs.OfType<ToolCallOutput>().Any() is false,
            InputTokens: dto?.Usage?.InputTokens,
            OutputTokens: dto?.Usage?.OutputTokens);
    }

    private static IReadOnlyList<ClaudeMessageRequest> BuildMessages(IReadOnlyList<LlmMessage> messages)
    {
        return messages
            .Where(message => message.Role != LlmMessageRole.System)
            .Select(MapMessage)
            .ToArray();
    }

    private static ClaudeMessageRequest MapMessage(LlmMessage message)
    {
        return message.Role switch
        {
            LlmMessageRole.Assistant => new ClaudeMessageRequest("assistant", [ClaudeContentBlockRequest.FromText(message.Content)]),
            LlmMessageRole.Tool => new ClaudeMessageRequest("user", [ClaudeContentBlockRequest.FromToolResult(message.ToolCallId, message.Content)]),
            _ => new ClaudeMessageRequest("user", BuildUserContent(message))
        };
    }

    private static IReadOnlyList<ClaudeContentBlockRequest> BuildUserContent(LlmMessage message)
    {
        if (!LlmAttachmentSupport.HasAttachments(message.Attachments))
        {
            return [ClaudeContentBlockRequest.FromText(message.Content)];
        }

        var blocks = new List<ClaudeContentBlockRequest>();
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            blocks.Add(ClaudeContentBlockRequest.FromText(message.Content));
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
                blocks.Add(ClaudeContentBlockRequest.FromImage(attachment.MediaType, base64Data));
                continue;
            }

            if (LlmAttachmentSupport.IsPdfDocument(attachment))
            {
                blocks.Add(ClaudeContentBlockRequest.FromDocument(attachment.MediaType, base64Data));
                continue;
            }

            if (LlmAttachmentSupport.TryBuildTranscriptFallback(attachment) is { } transcriptFallback)
            {
                blocks.Add(ClaudeContentBlockRequest.FromText(transcriptFallback));
                continue;
            }

            omitted.Add(attachment);
        }

        if (omitted.Count > 0)
        {
            blocks.Add(ClaudeContentBlockRequest.FromText(LlmAttachmentSupport.BuildAttachmentNotice(omitted)));
        }

        if (blocks.Count == 0)
        {
            blocks.Add(ClaudeContentBlockRequest.FromText(string.Empty));
        }

        return blocks;
    }

    private static IReadOnlyList<ClaudeToolDefinition> BuildTools(IReadOnlyList<ToolDefinition> tools)
    {
        return tools.Select(tool => new ClaudeToolDefinition(
            Name: tool.Name,
            Description: tool.Description,
            InputSchema: ParseSchema(tool.GetRequiredParametersSchema())))
            .ToArray();
    }

    private static JsonElement ParseSchema(string jsonSchema)
    {
        using var document = JsonDocument.Parse(jsonSchema);
        return document.RootElement.Clone();
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record ClaudeRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("system")] string? System,
        [property: JsonPropertyName("messages")] IReadOnlyList<ClaudeMessageRequest> Messages,
        [property: JsonPropertyName("tools")] IReadOnlyList<ClaudeToolDefinition>? Tools);

    private sealed record ClaudeMessageRequest(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] IReadOnlyList<ClaudeContentBlockRequest> Content);

    private sealed record ClaudeContentBlockRequest(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string? Text = null,
        [property: JsonPropertyName("source")] ClaudeContentSourceRequest? Source = null,
        [property: JsonPropertyName("tool_use_id")] string? ToolUseId = null,
        [property: JsonPropertyName("content")] string? Content = null)
    {
        public static ClaudeContentBlockRequest FromText(string text) => new("text", Text: text);

        public static ClaudeContentBlockRequest FromToolResult(string? toolUseId, string content) =>
            new("tool_result", ToolUseId: toolUseId, Content: content);

        public static ClaudeContentBlockRequest FromImage(string mediaType, string data) =>
            new("image", Source: ClaudeContentSourceRequest.FromBase64(mediaType, data));

        public static ClaudeContentBlockRequest FromDocument(string mediaType, string data) =>
            new("document", Source: ClaudeContentSourceRequest.FromBase64(mediaType, data));
    }

    private sealed record ClaudeContentSourceRequest(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("media_type")] string MediaType,
        [property: JsonPropertyName("data")] string Data)
    {
        public static ClaudeContentSourceRequest FromBase64(string mediaType, string data) =>
            new("base64", mediaType, data);
    }

    private sealed record ClaudeToolDefinition(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("input_schema")] JsonElement InputSchema);

    private sealed record ClaudeResponse(
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("content")] List<ClaudeContentBlock> Content,
        [property: JsonPropertyName("usage")] ClaudeUsage? Usage);

    private sealed record ClaudeContentBlock(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("input")] JsonElement Input);

    private sealed record ClaudeUsage(
        [property: JsonPropertyName("input_tokens")] int? InputTokens,
        [property: JsonPropertyName("output_tokens")] int? OutputTokens);
}
