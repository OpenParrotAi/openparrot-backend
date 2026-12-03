using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Egress.Llm;

public sealed class OllamaProviderClient(
    IProviderOutboundClientFactory outboundClientFactory,
    IConfiguration config,
    ILogger<OllamaProviderClient> logger,
    ProviderConnectionScope connectionScope,
    EgressPolicyOptions policy) : ILlmProviderClient
{
    public LlmProviderKind Provider => LlmProviderKind.Ollama;

    public async Task<LlmTurnResult> CompleteTurnAsync(LlmTurnRequest request, CancellationToken cancellationToken)
    {
        var connection = connectionScope.Current
            ?? throw LlmProviderFailures.MissingRuntimeConnection(Provider, request.Model);
        var url = LocalProviderEndpointResolver.ResolveOllamaChat(connection.BaseUrl);
        var payload = new OllamaChatRequest(
            Model: request.Model,
            Stream: false,
            Messages: BuildMessages(request),
            Tools: request.Tools.Count == 0 ? null : BuildTools(request.Tools),
            Options: request.MaxOutputTokens is int maxOutputTokens ? new { num_predict = maxOutputTokens } : null);

        try
        {
            using var client = outboundClientFactory.CreateClient(Provider, url);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(payload, options: JsonOptions)
            };
            if (!string.IsNullOrWhiteSpace(connection.ApiKey))
            {
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);
            }
            using var response = await client.SendAsync(httpRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var details = await HttpFailureSanitizer.DescribeAsync(response, policy.ErrorBodyBytes, cancellationToken);
                logger.LogWarning("Ollama turn completion failed: {Details}", details);
                throw LlmProviderFailures.HttpResponse(Provider, request.Model, response.StatusCode, details);
            }

            OllamaChatResponse? dto;
            try
            {
                dto = await response.Content.ReadFromJsonAsync<OllamaChatResponse>(JsonOptions, cancellationToken);
            }
            catch (JsonException ex)
            {
                throw LlmProviderFailures.MalformedResponse(Provider, request.Model, ex);
            }
            var outputs = new List<LlmOutputItem>();

            if (!string.IsNullOrWhiteSpace(dto?.Message?.Content))
            {
                outputs.Add(new TextOutput(dto.Message.Content.Trim()));
            }

            if (dto?.Message?.ToolCalls is { Count: > 0 })
            {
                var index = 0;
                foreach (var toolCall in dto.Message.ToolCalls)
                {
                    if (string.IsNullOrWhiteSpace(toolCall.Function?.Name))
                    {
                        continue;
                    }

                    outputs.Add(new ToolCallOutput(
                        ToolCallId: $"ollama_call_{++index}",
                        ToolName: toolCall.Function.Name!,
                        ArgumentsJson: toolCall.Function.Arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "{}" : toolCall.Function.Arguments.GetRawText()));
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
                IsFinal: dto?.Message?.ToolCalls is not { Count: > 0 },
                InputTokens: dto?.PromptEvalCount,
                OutputTokens: dto?.EvalCount);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw LlmHttpClientPolicy.CreateTimeoutException(Provider, request.Model, config, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            // HttpRequestException can embed the configured target and resolver
            // details. Keep operational logs stable and free of paths, queries,
            // credentials, and raw exception text.
            logger.LogWarning("Ollama turn completion failed because the approved endpoint could not be reached.");
            throw LlmProviderFailures.Transport(Provider, request.Model, ex);
        }
    }

    private static IReadOnlyList<OllamaMessageRequest> BuildMessages(LlmTurnRequest request)
    {
        var messages = new List<OllamaMessageRequest>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new OllamaMessageRequest("system", request.SystemPrompt));
        }

        messages.AddRange(request.Messages.Select(message => new OllamaMessageRequest(
            Role: MapRole(message.Role),
            Content: ResolveContent(message),
            Name: message.Name)));

        return messages;
    }

    private static IReadOnlyList<OllamaToolDefinition> BuildTools(IReadOnlyList<ToolDefinition> tools)
    {
        return tools.Select(tool => new OllamaToolDefinition(
            Type: "function",
            Function: new OllamaFunctionDefinition(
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
            LlmMessageRole.Assistant => "assistant",
            LlmMessageRole.Tool => "tool",
            _ => "user"
        };
    }

    private static string ResolveContent(LlmMessage message)
    {
        return message.Role == LlmMessageRole.User
            ? LlmAttachmentSupport.AppendAttachmentNotice(message.Content, message.Attachments)
            : message.Content;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record OllamaChatRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("stream")] bool Stream,
        [property: JsonPropertyName("messages")] IReadOnlyList<OllamaMessageRequest> Messages,
        [property: JsonPropertyName("tools")] IReadOnlyList<OllamaToolDefinition>? Tools,
        [property: JsonPropertyName("options")] object? Options);

    private sealed record OllamaMessageRequest(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("name")] string? Name = null);

    private sealed record OllamaToolDefinition(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("function")] OllamaFunctionDefinition Function);

    private sealed record OllamaFunctionDefinition(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("parameters")] JsonElement Parameters);

    private sealed record OllamaChatResponse(
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("message")] OllamaMessageResponse? Message,
        [property: JsonPropertyName("prompt_eval_count")] int? PromptEvalCount,
        [property: JsonPropertyName("eval_count")] int? EvalCount);

    private sealed record OllamaMessageResponse(
        [property: JsonPropertyName("role")] string? Role,
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls")] List<OllamaToolCall>? ToolCalls);

    private sealed record OllamaToolCall(
        [property: JsonPropertyName("function")] OllamaToolCallFunction? Function);

    private sealed record OllamaToolCallFunction(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("arguments")] JsonElement Arguments);
}
