using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class OllamaProviderClientTests
{
    [Fact]
    public async Task CompleteTurnAsync_ClassifiesTransportFailure_AsAvailabilityFailure()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var client = new OllamaProviderClient(
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(_ => throw new HttpRequestException("down")))),
            config,
            NullLogger<OllamaProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.Ollama, apiKey: null),
            P2PolicyTestValues.EgressPolicy());

        var exception = await Assert.ThrowsAsync<LlmProviderCallException>(() => client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Ollama,
            Model: "llama3.2",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "hello world")],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None));

        Assert.True(exception.IsAvailabilityFailure);
        Assert.Equal(LlmProviderKind.Ollama, exception.Provider);
    }

    [Fact]
    public async Task CompleteTurnAsync_ParsesToolCalls_AndIncludesToolsInRequest()
    {
        string? requestBody = null;
        var handler = new RecordingHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "model": "llama3.2",
                      "message": {
                        "role": "assistant",
                        "content": "Need to check the clock.",
                        "tool_calls": [
                          {
                            "function": {
                              "name": "clock",
                              "arguments": {
                                "timezone": "UTC"
                              }
                            }
                          }
                        ]
                      },
                      "prompt_eval_count": 14,
                      "eval_count": 6
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        var client = new OllamaProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            config,
            NullLogger<OllamaProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.Ollama, apiKey: null),
            P2PolicyTestValues.EgressPolicy());

        var result = await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Ollama,
            Model: "llama3.2",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "what time is it?")],
            Tools: [new ToolDefinition("clock", "Read time", "{\"type\":\"object\",\"properties\":{\"timezone\":{\"type\":\"string\"}}}", "builtin", 1000)],
            MaxToolIterations: 2), CancellationToken.None);

        Assert.False(result.IsFinal);
        Assert.Equal(2, result.Output.Count);
        var toolCall = Assert.IsType<ToolCallOutput>(result.Output[1]);
        Assert.Equal("clock", toolCall.ToolName);
        Assert.Contains("timezone", toolCall.ArgumentsJson, StringComparison.Ordinal);
        Assert.NotNull(requestBody);
        Assert.Contains("\"tools\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"clock\"", requestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_AppendsFallbackNotice_ForUnsupportedAttachments()
    {
        string? requestBody = null;
        var handler = new RecordingHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "model": "llama3.2",
                      "message": {
                        "role": "assistant",
                        "content": "ok"
                      },
                      "prompt_eval_count": 14,
                      "eval_count": 6
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        var client = new OllamaProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            config,
            NullLogger<OllamaProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.Ollama, apiKey: null),
            P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Ollama,
            Model: "llama3.2",
            SystemPrompt: "You are Jarvis.",
            Messages:
            [
                new LlmMessage(LlmMessageRole.User, string.Empty, Attachments:
                [
                    new MessageAttachment("att-1", AttachmentKind.Image, "image/png", "aGVsbG8=", "diagram.png", 5)
                ])
            ],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None);

        Assert.NotNull(requestBody);
        Assert.Contains("Unsupported attachments were omitted", requestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_AppendsTranscriptFallback_ForAudioAttachments()
    {
        string? requestBody = null;
        var handler = new RecordingHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "model": "gemma4",
                      "message": {
                        "role": "assistant",
                        "content": "ok"
                      },
                      "prompt_eval_count": 14,
                      "eval_count": 6
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        var client = new OllamaProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            config,
            NullLogger<OllamaProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.Ollama, apiKey: null),
            P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Ollama,
            Model: "gemma4",
            SystemPrompt: "You are Jarvis.",
            Messages:
            [
                new LlmMessage(LlmMessageRole.User, "Handle this voice note", Attachments:
                [
                    new MessageAttachment("att-audio", AttachmentKind.Audio, "audio/ogg", "aGVsbG8=", "voice.ogg", 5, TranscriptText: "Das ist ein Test.", TranscriptLanguage: "de")
                ])
            ],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None);

        Assert.NotNull(requestBody);
        Assert.Contains("Transcript for audio file \\u0027voice.ogg\\u0027 (language=de):\\nDas ist ein Test.", requestBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("Unsupported attachments were omitted", requestBody!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://ollama.example", "https://ollama.example/api/chat")]
    [InlineData("https://ollama.example/api", "https://ollama.example/api/chat")]
    [InlineData("https://ollama.example/api/chat", "https://ollama.example/api/chat")]
    [InlineData("https://ollama.example/api/tags", "https://ollama.example/api/chat")]
    public async Task CompleteTurnAsync_NormalizesApiBaseAndSendsOptionalBearerCredential(
        string baseUrl,
        string expectedTarget)
    {
        string? authorization = null;
        var handler = new RecordingHandler(request =>
        {
            authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"model":"gemma4","message":{"role":"assistant","content":"ok"}}""",
                    Encoding.UTF8,
                    "application/json")
            });
        });
        var factory = new StubHttpClientFactory(new HttpClient(handler));
        var client = new OllamaProviderClient(
            factory,
            new ConfigurationBuilder().AddInMemoryCollection().Build(),
            NullLogger<OllamaProviderClient>.Instance,
            ProviderClientTestConnection.Scope(
                LlmProviderKind.Ollama,
                apiKey: "ollama-key",
                baseUrl: baseUrl),
            P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
            "jarvis",
            LlmProviderKind.Ollama,
            "gemma4",
            "system",
            [new LlmMessage(LlmMessageRole.User, "hello")],
            [],
            1), CancellationToken.None);

        Assert.Equal(expectedTarget, factory.LastTargetUrl);
        Assert.Equal("Bearer ollama-key", authorization);
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IProviderOutboundClientFactory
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
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return handler(request);
        }
    }
}
