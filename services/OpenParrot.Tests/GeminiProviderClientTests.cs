using System.Net;
using System.Text;
using System.Text.Json;
using OpenParrot.Shared.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class GeminiProviderClientTests
{
    [Fact]
    public async Task CompleteTurnAsync_ReturnsConfigurationFailure_WhenApiKeyMissing()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var client = new GeminiProviderClient(
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(_ => throw new InvalidOperationException("should not send")))),
            NullLogger<GeminiProviderClient>.Instance,
            config,
            ProviderClientTestConnection.Scope(LlmProviderKind.Gemini, apiKey: null),
            P2PolicyTestValues.EgressPolicy());

        var exception = await Assert.ThrowsAsync<LlmProviderCallException>(() => client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Gemini,
            Model: "gemini-2.0-flash",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "hello world")],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None));

        Assert.Equal(LlmProviderFailureKind.Configuration, exception.FailureKind);
        Assert.False(exception.IsAvailabilityFailure);
        Assert.Contains("gemini-2.0-flash", exception.Message, StringComparison.Ordinal);
  }

  [Fact]
  public async Task CompleteTurnAsync_ClassifiesRetryableProviderFailure_AsAvailabilityFailure()
  {
    var attempts = 0;
    var client = new GeminiProviderClient(
      new StubHttpClientFactory(new HttpClient(new RecordingHandler(_ =>
      {
          attempts++;
          return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
      }))) ,
      NullLogger<GeminiProviderClient>.Instance,
      ApiKeyConfig(),
      ProviderClientTestConnection.Scope(LlmProviderKind.Gemini),
      P2PolicyTestValues.EgressPolicy());

    var exception = await Assert.ThrowsAsync<LlmProviderCallException>(() => client.CompleteTurnAsync(new LlmTurnRequest(
      AgentId: "jarvis",
      Provider: LlmProviderKind.Gemini,
      Model: "gemini-3.1-flash-lite-preview",
      SystemPrompt: "You are Jarvis.",
      Messages: [new LlmMessage(LlmMessageRole.User, "Execute the explicitly selected skill 'news-summary' and complete the requested workflow.")],
      Tools: [],
      MaxToolIterations: 2), CancellationToken.None));

    Assert.True(exception.IsAvailabilityFailure);
    Assert.Equal(HttpStatusCode.BadGateway, exception.StatusCode);
    Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task CompleteTurnAsync_RetriesTransientFailures_AndReturnsSuccess()
    {
        var attempts = 0;
        var client = new GeminiProviderClient(
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(_ =>
            {
                attempts++;
                if (attempts < 3)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "candidates": [
                            {
                              "content": {
                                "parts": [
                                  { "text": "Recovered after retry." }
                                ]
                              }
                            }
                          ],
                          "usageMetadata": {
                            "promptTokenCount": 12,
                            "candidatesTokenCount": 5
                          }
                        }
                        """,
                        Encoding.UTF8,
                        "application/json")
                });
            }))),
            NullLogger<GeminiProviderClient>.Instance,
            ApiKeyConfig(),
            ProviderClientTestConnection.Scope(LlmProviderKind.Gemini),
            P2PolicyTestValues.EgressPolicy());

        var result = await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Gemini,
            Model: "gemini-2.0-flash",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "hello world")],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None);

        var text = Assert.IsType<TextOutput>(Assert.Single(result.Output));
        Assert.Equal(3, attempts);
        Assert.Equal("Recovered after retry.", text.Text);
    }

    [Fact]
    public async Task CompleteTurnAsync_DoesNotRetryNonRetryableFailures()
    {
        var attempts = 0;
        var client = new GeminiProviderClient(
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(_ =>
            {
                attempts++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }))),
            NullLogger<GeminiProviderClient>.Instance,
            ApiKeyConfig(),
            ProviderClientTestConnection.Scope(LlmProviderKind.Gemini),
            P2PolicyTestValues.EgressPolicy());

        var exception = await Assert.ThrowsAsync<LlmProviderCallException>(() => client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Gemini,
            Model: "gemini-3.1-flash-lite-preview",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "hello world")],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None));

        Assert.Equal(1, attempts);
        Assert.Equal(LlmProviderFailureKind.Request, exception.FailureKind);
        Assert.False(exception.IsAvailabilityFailure);
    }

    [Fact]
    public async Task CompleteTurnAsync_ParsesFunctionCalls_AndIncludesToolsInRequest()
    {
        string? requestBody = null;
      Uri? requestUri = null;
      string? apiKeyHeader = null;
        var handler = new RecordingHandler(async request =>
        {
        requestUri = request.RequestUri;
        apiKeyHeader = request.Headers.TryGetValues("x-goog-api-key", out var values) ? values.Single() : null;
            requestBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "candidates": [
                        {
                          "content": {
                            "parts": [
                              {
                                "text": "Need to check the clock."
                              },
                              {
                                "functionCall": {
                                  "id": "call-123",
                                  "name": "clock",
                                  "args": {
                                    "timezone": "UTC"
                                  }
                                },
                                "thoughtSignature": "sig-123"
                              }
                            ]
                          }
                        }
                      ],
                      "usageMetadata": {
                        "promptTokenCount": 12,
                        "candidatesTokenCount": 5
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        var client = new GeminiProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<GeminiProviderClient>.Instance,
            ApiKeyConfig(),
            ProviderClientTestConnection.Scope(LlmProviderKind.Gemini),
            P2PolicyTestValues.EgressPolicy());

        var result = await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Gemini,
            Model: "gemini-2.0-flash",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "what time is it?")],
            Tools: [new ToolDefinition("clock", "Read time", "{\"type\":\"object\",\"properties\":{\"timezone\":{\"type\":\"string\"}}}", "builtin", 1000)],
          MaxToolIterations: 2), CancellationToken.None);

        Assert.False(result.IsFinal);
        Assert.Equal(2, result.Output.Count);
        var toolCall = Assert.IsType<ToolCallOutput>(result.Output[1]);
        Assert.Equal("call-123", toolCall.ToolCallId);
        Assert.Equal("clock", toolCall.ToolName);
        Assert.Contains("timezone", toolCall.ArgumentsJson, StringComparison.Ordinal);
        Assert.Equal("sig-123", toolCall.ThoughtSignature);
        Assert.NotNull(requestBody);
        Assert.NotNull(requestUri);
        Assert.DoesNotContain("key=test-key", requestUri!.ToString(), StringComparison.Ordinal);
        Assert.Equal("test-key", apiKeyHeader);
        Assert.Contains("\"tools\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"functionDeclarations\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"systemInstruction\"", requestBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("\"system_instruction\"", requestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_PreservesBuiltInToolJsonSchemas()
    {
        var tools = BuiltInToolCatalog.CreateDictionary().Values.ToArray();
        var handler = new RecordingHandler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var declarations = body.RootElement.GetProperty("tools")[0].GetProperty("functionDeclarations");
            Assert.Equal(tools.Length, declarations.GetArrayLength());
            foreach (var declaration in declarations.EnumerateArray())
            {
                var tool = Assert.Single(tools, tool => tool.Name == declaration.GetProperty("name").GetString());
                Assert.False(declaration.TryGetProperty("parameters", out _));
                using var expected = JsonDocument.Parse(tool.GetRequiredParametersSchema());
                Assert.True(JsonElement.DeepEquals(expected.RootElement, declaration.GetProperty("parametersJsonSchema")), tool.Name);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"candidates":[{"content":{"parts":[{"text":"Hello"}]}}]}""", Encoding.UTF8, "application/json")
            };
        });
        var client = new GeminiProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<GeminiProviderClient>.Instance,
            ApiKeyConfig(),
            ProviderClientTestConnection.Scope(LlmProviderKind.Gemini),
            P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
            "conrad", LlmProviderKind.Gemini, "gemini-test", "System prompt",
            [new LlmMessage(LlmMessageRole.User, "Welche skills kennst du?")], tools, 2), CancellationToken.None);
    }

    [Fact]
    public async Task CompleteTurnAsync_ReplaysFunctionCallsAndResponses_WithIdsAndThoughtSignature()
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
                      "candidates": [
                        {
                          "content": {
                            "parts": [
                              {
                                "text": "done"
                              }
                            ]
                          }
                        }
                      ],
                      "usageMetadata": {
                        "promptTokenCount": 12,
                        "candidatesTokenCount": 5
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var client = new GeminiProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<GeminiProviderClient>.Instance,
            ApiKeyConfig(),
            ProviderClientTestConnection.Scope(LlmProviderKind.Gemini),
            P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Gemini,
            Model: "gemini-3.1-flash-lite-preview",
            SystemPrompt: "You are Jarvis.",
            Messages:
            [
                new LlmMessage(LlmMessageRole.User, "Check the weather in Paris and London."),
                new LlmMessage(
                    LlmMessageRole.Assistant,
                    string.Empty,
                    ToolCalls:
                    [
                        new LlmToolCall("call-paris", "get_weather", "{\"location\":\"Paris\"}", "sig-paris"),
                        new LlmToolCall("call-london", "get_weather", "{\"location\":\"London\"}")
                    ]),
                new LlmMessage(LlmMessageRole.Tool, "{\"temp\":\"15C\"}", ToolCallId: "call-paris", Name: "get_weather"),
                new LlmMessage(LlmMessageRole.Tool, "{\"temp\":\"12C\"}", ToolCallId: "call-london", Name: "get_weather")
            ],
            Tools: [new ToolDefinition("get_weather", "Get weather", "{\"type\":\"object\",\"properties\":{\"location\":{\"type\":\"string\"}},\"required\":[\"location\"]}", "builtin", 1000)],
            MaxToolIterations: 2), CancellationToken.None);

        Assert.NotNull(requestBody);
        Assert.Contains("\"functionCall\":{\"name\":\"get_weather\",\"args\":{\"location\":\"Paris\"},\"id\":\"call-paris\"}", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"thoughtSignature\":\"sig-paris\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"functionCall\":{\"name\":\"get_weather\",\"args\":{\"location\":\"London\"},\"id\":\"call-london\"}", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"functionResponse\":{\"name\":\"get_weather\",\"response\":{\"temp\":\"15C\"},\"id\":\"call-paris\"}", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"functionResponse\":{\"name\":\"get_weather\",\"response\":{\"temp\":\"12C\"},\"id\":\"call-london\"}", requestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_EmitsInlineData_ForUserAttachments()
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
                      "candidates": [
                        {
                          "content": {
                            "parts": [
                              {
                                "text": "Image received."
                              }
                            ]
                          }
                        }
                      ],
                      "usageMetadata": {
                        "promptTokenCount": 12,
                        "candidatesTokenCount": 5
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        var client = new GeminiProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<GeminiProviderClient>.Instance,
            ApiKeyConfig(),
            ProviderClientTestConnection.Scope(LlmProviderKind.Gemini),
            P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Gemini,
            Model: "gemini-2.0-flash",
            SystemPrompt: "You are Jarvis.",
            Messages:
            [
                new LlmMessage(LlmMessageRole.User, "Describe this file", Attachments:
                [
                    new MessageAttachment("att-1", AttachmentKind.Document, "application/pdf", "aGVsbG8=", "report.pdf", 5)
                ])
            ],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None);

        Assert.NotNull(requestBody);
        Assert.Contains("\"inlineData\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"mimeType\":\"application/pdf\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"data\":\"aGVsbG8=\"", requestBody!, StringComparison.Ordinal);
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
                      "candidates": [
                        {
                          "content": {
                            "parts": [
                              { "text": "ok" }
                            ]
                          }
                        }
                      ],
                      "usageMetadata": {
                        "promptTokenCount": 12,
                        "candidatesTokenCount": 5
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        var client = new GeminiProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<GeminiProviderClient>.Instance,
            ApiKeyConfig(),
            ProviderClientTestConnection.Scope(LlmProviderKind.Gemini),
            P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.Gemini,
            Model: "gemini-2.0-flash",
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
        Assert.DoesNotContain("\"inlineData\"", requestBody!, StringComparison.Ordinal);
    }

    private static IConfiguration ApiKeyConfig() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Llm:Gemini:ApiKey"] = "test-key"
        }).Build();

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
