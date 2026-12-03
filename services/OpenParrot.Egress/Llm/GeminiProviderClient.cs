using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Egress.Llm;

public sealed class GeminiProviderClient(
    IProviderOutboundClientFactory outboundClientFactory,
    ILogger<GeminiProviderClient> logger,
    IConfiguration config,
    ProviderConnectionScope connectionScope,
    EgressPolicyOptions policy) : ILlmProviderClient
{
    private const string ThoughtSignatureBypassValue = "skip_thought_signature_validator";

    public LlmProviderKind Provider => LlmProviderKind.Gemini;

    public async Task<LlmTurnResult> CompleteTurnAsync(LlmTurnRequest request, CancellationToken cancellationToken)
    {
        var connection = connectionScope.Current
            ?? throw LlmProviderFailures.MissingRuntimeConnection(Provider, request.Model);
        var apiKey = connection.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw LlmProviderFailures.MissingApiKey(Provider, request.Model);
        }

        var baseUrl = connection.BaseUrl;
        var url = $"{baseUrl.TrimEnd('/')}/models/{request.Model}:generateContent";

        var payload = new GeminiRequest(
            SystemInstruction: string.IsNullOrWhiteSpace(request.SystemPrompt)
                ? null
                : new GeminiSystemInstruction([new GeminiTextPart(request.SystemPrompt)]),
            Contents: BuildContents(request.Messages),
            Tools: request.Tools.Count == 0 ? null : [new GeminiToolContainer(BuildFunctionDeclarations(request.Tools))],
            GenerationConfig: request.MaxOutputTokens is int maxOutputTokens ? new GeminiGenerationConfig(maxOutputTokens) : null);

        using var client = outboundClientFactory.CreateClient(Provider, url);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
        httpRequest.Headers.Add("x-goog-api-key", apiKey);

        HttpResponseMessage response;
        try
        {
            response = await SendWithRetryAsync(client, httpRequest, request.Model, cancellationToken);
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
            logger.LogWarning("Gemini turn completion failed for model {Model}: {Details}", request.Model, details);
            throw LlmProviderFailures.HttpResponse(Provider, request.Model, response.StatusCode, details);
        }

        GeminiResponse? dto;
        try
        {
            dto = await response.Content.ReadFromJsonAsync<GeminiResponse>(JsonOptions, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw LlmProviderFailures.MalformedResponse(Provider, request.Model, ex);
        }
        var outputs = new List<LlmOutputItem>();
        var parts = dto?.Candidates.FirstOrDefault()?.Content?.Parts ?? [];
        var toolIndex = 0;

        foreach (var part in parts)
        {
            if (!string.IsNullOrWhiteSpace(part.Text))
            {
                outputs.Add(new TextOutput(part.Text.Trim()));
            }

            if (part.FunctionCall is { } functionCall && !string.IsNullOrWhiteSpace(functionCall.Name))
            {
                outputs.Add(new ToolCallOutput(
                    functionCall.Id ?? $"gemini_call_{++toolIndex}",
                    functionCall.Name!,
                    functionCall.Args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "{}" : functionCall.Args.GetRawText(),
                    part.ThoughtSignature));
            }
        }

        if (outputs.Count == 0)
        {
            throw LlmProviderFailures.EmptyResponse(Provider, request.Model);
        }

        return new LlmTurnResult(
            Provider: Provider.ToString(),
            Model: request.Model,
            Output: outputs,
            IsFinal: outputs.OfType<ToolCallOutput>().Any() is false,
            InputTokens: dto?.UsageMetadata?.PromptTokenCount,
            OutputTokens: dto?.UsageMetadata?.CandidatesTokenCount);
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpClient client,
        HttpRequestMessage httpRequest,
        string model,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage? lastResponse = null;

        for (var attempt = 1; attempt <= GeminiMaxAttempts; attempt++)
        {
            lastResponse?.Dispose();
            var requestClone = await CloneRequestAsync(httpRequest, cancellationToken);
            var response = await client.SendAsync(requestClone, cancellationToken);

            if (!ShouldRetry(response.StatusCode) || attempt == GeminiMaxAttempts)
            {
                return response;
            }

            lastResponse = response;
            logger.LogWarning(
                "Gemini turn completion attempt {Attempt}/{MaxAttempts} failed with retryable status {Status} for model {Model}; retrying in {DelayMs} ms.",
                attempt,
                GeminiMaxAttempts,
                (int)response.StatusCode,
                model,
                GeminiRetryDelayMs);

            if (GeminiRetryDelayMs > 0)
            {
                await Task.Delay(GeminiRetryDelayMs, cancellationToken);
            }
        }

        throw new InvalidOperationException("Gemini retry loop exited without returning a response.");
    }

    private static bool ShouldRetry(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.RequestTimeout
            || statusCode == HttpStatusCode.TooManyRequests
            || statusCode == HttpStatusCode.BadGateway
            || statusCode == HttpStatusCode.ServiceUnavailable
            || statusCode == HttpStatusCode.GatewayTimeout
            || (int)statusCode >= 500;
    }

    private static async Task<HttpRequestMessage> CloneRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri);

        foreach (var header in request.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (request.Content is not null)
        {
            var contentBytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var contentClone = new ByteArrayContent(contentBytes);

            foreach (var header in request.Content.Headers)
            {
                contentClone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            clone.Content = contentClone;
        }

        clone.Version = request.Version;
        clone.VersionPolicy = request.VersionPolicy;

        foreach (var option in request.Options)
        {
            clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
        }

        return clone;
    }

    private static IReadOnlyList<GeminiContentRequest> BuildContents(IReadOnlyList<LlmMessage> messages)
    {
        return messages
            .Where(message => message.Role != LlmMessageRole.System)
            .Select(MapMessage)
            .ToArray();
    }

    private static GeminiContentRequest MapMessage(LlmMessage message)
    {
        return message.Role switch
        {
            LlmMessageRole.Assistant => new GeminiContentRequest("model", BuildAssistantParts(message)),
            LlmMessageRole.Tool => new GeminiContentRequest("user", [GeminiPartRequest.FromFunctionResponse(message.Name ?? "tool", ParseJsonOrWrap(message.Content), message.ToolCallId)]),
            _ => new GeminiContentRequest("user", BuildUserParts(message))
        };
    }

    private static IReadOnlyList<GeminiPartRequest> BuildAssistantParts(LlmMessage message)
    {
        var parts = new List<GeminiPartRequest>();

        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            parts.Add(GeminiPartRequest.FromText(message.Content));
        }

        if (message.ToolCalls is { Count: > 0 })
        {
            for (var index = 0; index < message.ToolCalls.Count; index++)
            {
                var toolCall = message.ToolCalls[index];
                var thoughtSignature = index == 0
                    ? toolCall.ThoughtSignature ?? ThoughtSignatureBypassValue
                    : toolCall.ThoughtSignature;

                parts.Add(GeminiPartRequest.FromFunctionCall(
                    toolCall.ToolName,
                    ParseJsonOrWrap(toolCall.ArgumentsJson),
                    toolCall.ToolCallId,
                    thoughtSignature));
            }
        }

        if (parts.Count == 0)
        {
            parts.Add(GeminiPartRequest.FromText(string.Empty));
        }

        return parts;
    }

    private static IReadOnlyList<GeminiPartRequest> BuildUserParts(LlmMessage message)
    {
        if (!LlmAttachmentSupport.HasAttachments(message.Attachments))
        {
            return [GeminiPartRequest.FromText(message.Content)];
        }

        var parts = new List<GeminiPartRequest>();
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            parts.Add(GeminiPartRequest.FromText(message.Content));
        }

        var omitted = new List<MessageAttachment>();
        foreach (var attachment in message.Attachments!)
        {
            var base64Data = LlmAttachmentSupport.TryResolveBase64Data(attachment);
            if (string.IsNullOrWhiteSpace(base64Data))
            {
                if (LlmAttachmentSupport.TryBuildTranscriptFallback(attachment) is { } missingPayloadTranscriptFallback)
                {
                    parts.Add(GeminiPartRequest.FromText(missingPayloadTranscriptFallback));
                }
                else
                {
                    omitted.Add(attachment);
                }
                continue;
            }

            if (LlmAttachmentSupport.IsAudio(attachment))
            {
                if (LlmAttachmentSupport.TryBuildTranscriptFallback(attachment) is { } transcriptFallback)
                {
                    parts.Add(GeminiPartRequest.FromText(transcriptFallback));
                }
                else
                {
                    omitted.Add(attachment);
                }

                continue;
            }

            parts.Add(GeminiPartRequest.FromInlineData(attachment.MediaType, base64Data));
        }

        if (omitted.Count > 0)
        {
            parts.Add(GeminiPartRequest.FromText(LlmAttachmentSupport.BuildAttachmentNotice(omitted)));
        }

        if (parts.Count == 0)
        {
            parts.Add(GeminiPartRequest.FromText(string.Empty));
        }

        return parts;
    }

    private static IReadOnlyList<GeminiFunctionDeclaration> BuildFunctionDeclarations(IReadOnlyList<ToolDefinition> tools)
    {
        return tools.Select(tool => new GeminiFunctionDeclaration(
            Name: tool.Name,
            Description: tool.Description,
            ParametersJsonSchema: ParseSchema(tool.GetRequiredParametersSchema())))
            .ToArray();
    }

    private static JsonElement ParseSchema(string jsonSchema)
    {
        using var document = JsonDocument.Parse(jsonSchema);
        // Tool definitions are JSON Schema, including free-form objects and arrays.
        // Gemini's parameters Schema field cannot represent those losslessly.
        return document.RootElement.Clone();
    }

    private static JsonElement ParseJsonOrWrap(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { content = json }));
            return document.RootElement.Clone();
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private const int GeminiMaxAttempts = 3;
    private const int GeminiRetryDelayMs = 200;

    private sealed record GeminiRequest(
        [property: JsonPropertyName("systemInstruction")] GeminiSystemInstruction? SystemInstruction,
        [property: JsonPropertyName("contents")] IReadOnlyList<GeminiContentRequest> Contents,
        [property: JsonPropertyName("tools")] IReadOnlyList<GeminiToolContainer>? Tools,
        [property: JsonPropertyName("generationConfig")] GeminiGenerationConfig? GenerationConfig);

    private sealed record GeminiGenerationConfig(
        [property: JsonPropertyName("maxOutputTokens")] int MaxOutputTokens);

    private sealed record GeminiSystemInstruction(
        [property: JsonPropertyName("parts")] IReadOnlyList<GeminiTextPart> Parts);

    private sealed record GeminiTextPart(
        [property: JsonPropertyName("text")] string Text);

    private sealed record GeminiContentRequest(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("parts")] IReadOnlyList<GeminiPartRequest> Parts);

    private sealed record GeminiPartRequest(
        [property: JsonPropertyName("text")] string? Text = null,
        [property: JsonPropertyName("functionCall")] GeminiFunctionCallRequest? FunctionCall = null,
        [property: JsonPropertyName("functionResponse")] GeminiFunctionResponseRequest? FunctionResponse = null,
        [property: JsonPropertyName("inlineData")] GeminiInlineDataRequest? InlineData = null,
        [property: JsonPropertyName("thoughtSignature")] string? ThoughtSignature = null)
    {
        public static GeminiPartRequest FromText(string text) => new(Text: text);

        public static GeminiPartRequest FromFunctionCall(string name, JsonElement args, string? id, string? thoughtSignature) =>
            new(FunctionCall: new GeminiFunctionCallRequest(name, args, id), ThoughtSignature: thoughtSignature);

        public static GeminiPartRequest FromFunctionResponse(string name, JsonElement response, string? id) =>
            new(FunctionResponse: new GeminiFunctionResponseRequest(name, response, id));

        public static GeminiPartRequest FromInlineData(string mimeType, string data) =>
            new(InlineData: new GeminiInlineDataRequest(mimeType, data));
    }

    private sealed record GeminiFunctionCallRequest(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("args")] JsonElement Args,
        [property: JsonPropertyName("id")] string? Id);

    private sealed record GeminiInlineDataRequest(
        [property: JsonPropertyName("mimeType")] string MimeType,
        [property: JsonPropertyName("data")] string Data);

    private sealed record GeminiFunctionResponseRequest(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("response")] JsonElement Response,
        [property: JsonPropertyName("id")] string? Id);

    private sealed record GeminiToolContainer(
        [property: JsonPropertyName("functionDeclarations")] IReadOnlyList<GeminiFunctionDeclaration> FunctionDeclarations);

    private sealed record GeminiFunctionDeclaration(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("parametersJsonSchema")] JsonElement ParametersJsonSchema);

    private sealed record GeminiResponse(
        [property: JsonPropertyName("candidates")] List<GeminiCandidate> Candidates,
        [property: JsonPropertyName("usageMetadata")] GeminiUsageMetadata? UsageMetadata);

    private sealed record GeminiCandidate(
        [property: JsonPropertyName("content")] GeminiContent? Content);

    private sealed record GeminiContent(
        [property: JsonPropertyName("parts")] List<GeminiPart> Parts);

    private sealed record GeminiPart(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("functionCall")] GeminiFunctionCall? FunctionCall,
        [property: JsonPropertyName("thoughtSignature")] string? ThoughtSignature);

    private sealed record GeminiFunctionCall(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("args")] JsonElement Args);

    private sealed record GeminiUsageMetadata(
        [property: JsonPropertyName("promptTokenCount")] int? PromptTokenCount,
        [property: JsonPropertyName("candidatesTokenCount")] int? CandidatesTokenCount);
}
