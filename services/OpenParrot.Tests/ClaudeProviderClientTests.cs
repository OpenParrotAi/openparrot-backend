using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ClaudeProviderClientTests
{
    [Fact]
    public async Task CompleteTurnAsync_ReturnsConfigurationFailure_WhenApiKeyMissing()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var client = new ClaudeProviderClient(
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(_ => throw new InvalidOperationException("should not send")))),
            NullLogger<ClaudeProviderClient>.Instance,
            config,
            ProviderClientTestConnection.Scope(LlmProviderKind.Claude, apiKey: null),
            P2PolicyTestValues.EgressPolicy());

        var exception = await Assert.ThrowsAsync<LlmProviderCallException>(() => client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Claude,
            Model: "claude-3-5-sonnet-latest",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "hello world")],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None));

        Assert.Equal(LlmProviderFailureKind.Configuration, exception.FailureKind);
        Assert.False(exception.IsAvailabilityFailure);
    }

    [Fact]
    public async Task CompleteTurnAsync_ParsesToolUse_AndIncludesToolsInRequest()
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
                      "model": "claude-3-5-sonnet-latest",
                      "content": [
                        {
                          "type": "text",
                          "text": "Need to check the clock."
                        },
                        {
                          "type": "tool_use",
                          "id": "toolu_1",
                          "name": "clock",
                          "input": {
                            "timezone": "UTC"
                          }
                        }
                      ],
                      "usage": {
                        "input_tokens": 12,
                        "output_tokens": 5
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Llm:Claude:ApiKey"] = "test-key"
        }).Build();

        var client = new ClaudeProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<ClaudeProviderClient>.Instance,
            config,
            ProviderClientTestConnection.Scope(LlmProviderKind.Claude),
            P2PolicyTestValues.EgressPolicy());

        var result = await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Claude,
            Model: "claude-3-5-sonnet-latest",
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
        Assert.Contains("\"input_schema\"", requestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_EmitsImageBlocks_ForUserAttachments()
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
                      "model": "claude-3-5-sonnet-latest",
                      "content": [
                        {
                          "type": "text",
                          "text": "Image received."
                        }
                      ],
                      "usage": {
                        "input_tokens": 12,
                        "output_tokens": 5
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Llm:Claude:ApiKey"] = "test-key"
        }).Build();

        var client = new ClaudeProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<ClaudeProviderClient>.Instance,
            config,
            ProviderClientTestConnection.Scope(LlmProviderKind.Claude),
            P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Claude,
            Model: "claude-3-5-sonnet-latest",
            SystemPrompt: "You are Jarvis.",
            Messages:
            [
                new LlmMessage(LlmMessageRole.User, "Describe this image", Attachments:
                [
                    new MessageAttachment("att-1", AttachmentKind.Image, "image/png", "aGVsbG8=", "diagram.png", 5)
                ])
            ],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None);

        Assert.NotNull(requestBody);
        Assert.Contains("\"type\":\"image\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"source\":{\"type\":\"base64\",\"media_type\":\"image/png\",\"data\":\"aGVsbG8=\"}", requestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_UsesTranscriptFallback_ForAudioAttachments()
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
                      "model": "claude-3-5-sonnet-latest",
                      "content": [
                        { "type": "text", "text": "ok" }
                      ],
                      "usage": {
                        "input_tokens": 12,
                        "output_tokens": 5
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Llm:Claude:ApiKey"] = "test-key"
        }).Build();

        var client = new ClaudeProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<ClaudeProviderClient>.Instance,
            config,
            ProviderClientTestConnection.Scope(LlmProviderKind.Claude),
            P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Claude,
            Model: "claude-3-5-sonnet-latest",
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
        Assert.DoesNotContain("\"type\":\"image\"", requestBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("\"type\":\"document\"", requestBody!, StringComparison.Ordinal);
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IProviderOutboundClientFactory
    {
        public HttpClient CreateClient(LlmProviderKind provider, string targetUrl) => client;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return handler(request);
        }
    }
}
