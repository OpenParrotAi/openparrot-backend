using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class LMStudioProviderClientTests
{
    [Theory]
    [InlineData("https://lmstudio.example", "https://lmstudio.example/v1/chat/completions")]
    [InlineData("https://lmstudio.example/v1", "https://lmstudio.example/v1/chat/completions")]
    [InlineData("https://lmstudio.example/v1/chat/completions", "https://lmstudio.example/v1/chat/completions")]
    [InlineData("https://lmstudio.example/v1/models", "https://lmstudio.example/v1/chat/completions")]
    public async Task CompleteTurnAsync_NormalizesEndpointAndParsesUsage(
        string baseUrl,
        string expectedTarget)
    {
        string? body = null;
        string? authorization = null;
        var handler = new RecordingHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            authorization = request.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "model":"local-model",
                      "choices":[{"message":{"content":"done"}}],
                      "usage":{"prompt_tokens":11,"completion_tokens":4}
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var factory = new RecordingFactory(new HttpClient(handler));
        var client = CreateClient(factory, baseUrl, "lm-key");

        var result = await client.CompleteTurnAsync(Request([]), CancellationToken.None);

        Assert.Equal(expectedTarget, factory.LastTargetUrl);
        Assert.Equal("Bearer lm-key", authorization);
        Assert.Equal("LMStudio", result.Provider);
        Assert.Equal(11, result.InputTokens);
        Assert.Equal(4, result.OutputTokens);
        Assert.Equal("done", Assert.IsType<TextOutput>(Assert.Single(result.Output)).Text);
        Assert.Contains("\"model\":\"local-model\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_IsKeylessAndParsesToolCalls()
    {
        string? authorization = null;
        var handler = new RecordingHandler(request =>
        {
            authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "model":"local-model",
                      "choices":[{"message":{"content":null,"tool_calls":[{"id":"call-1","function":{"name":"clock","arguments":"{\"timezone\":\"UTC\"}"}}]}}]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            });
        });
        var factory = new RecordingFactory(new HttpClient(handler));
        var client = CreateClient(factory, "http://localhost:1234/v1", apiKey: null);

        var result = await client.CompleteTurnAsync(
            Request([new ToolDefinition("clock", "Read time", "{\"type\":\"object\"}", "builtin", 1000)]),
            CancellationToken.None);

        Assert.Null(authorization);
        Assert.False(result.IsFinal);
        var toolCall = Assert.IsType<ToolCallOutput>(Assert.Single(result.Output));
        Assert.Equal("call-1", toolCall.ToolCallId);
        Assert.Equal("clock", toolCall.ToolName);
    }

    [Fact]
    public async Task CompleteTurnAsync_SerializesAttachmentsToolsAndToolResponses()
    {
        string? body = null;
        var handler = new RecordingHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"model":"local-model","choices":[{"message":{"content":"done"}}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var client = CreateClient(
            new RecordingFactory(new HttpClient(handler)),
            "https://lmstudio.example/v1",
            apiKey: null);
        var request = Request([new ToolDefinition("clock", "Read time", "{\"type\":\"object\"}", "builtin", 1000)]) with
        {
            Messages =
            [
                new LlmMessage(LlmMessageRole.User, "Describe this image", Attachments:
                [
                    new MessageAttachment("att-image", AttachmentKind.Image, "image/png", "aGVsbG8=", "diagram.png", 5)
                ]),
                new LlmMessage(
                    LlmMessageRole.Assistant,
                    string.Empty,
                    ToolCalls: [new LlmToolCall("call-1", "clock", "{\"timezone\":\"UTC\"}")]),
                new LlmMessage(LlmMessageRole.Tool, "{\"time\":\"12:00\"}", ToolCallId: "call-1", Name: "clock")
            ]
        };

        await client.CompleteTurnAsync(request, CancellationToken.None);

        using var document = JsonDocument.Parse(Assert.IsType<string>(body));
        var root = document.RootElement;
        Assert.Equal("image_url", root.GetProperty("messages")[1].GetProperty("content")[1].GetProperty("type").GetString());
        Assert.Equal("call-1", root.GetProperty("messages")[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("call-1", root.GetProperty("messages")[3].GetProperty("tool_call_id").GetString());
        Assert.Equal("clock", root.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
    }

    private static LMStudioProviderClient CreateClient(
        IProviderOutboundClientFactory factory,
        string baseUrl,
        string? apiKey) => new(
            factory,
            new ConfigurationBuilder().AddInMemoryCollection().Build(),
            NullLogger<LMStudioProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.LMStudio, apiKey, baseUrl),
            P2PolicyTestValues.EgressPolicy());

    private static LlmTurnRequest Request(IReadOnlyList<ToolDefinition> tools) => new(
        "jarvis",
        LlmProviderKind.LMStudio,
        "local-model",
        "system",
        [new LlmMessage(LlmMessageRole.User, "hello")],
        tools,
        2,
        64);

    private sealed class RecordingFactory(HttpClient client) : IProviderOutboundClientFactory
    {
        public string? LastTargetUrl { get; private set; }

        public HttpClient CreateClient(LlmProviderKind provider, string targetUrl)
        {
            LastTargetUrl = targetUrl;
            return client;
        }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request);
    }
}
