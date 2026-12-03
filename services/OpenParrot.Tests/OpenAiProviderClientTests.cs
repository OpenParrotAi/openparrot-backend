using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class OpenAiProviderClientTests
{
    [Fact]
    public async Task CompleteTurnAsync_ReturnsConfigurationError_WhenApiKeyMissing()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var client = new OpenAiProviderClient(
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(_ => throw new InvalidOperationException("should not send")))),
            config,
            NullLogger<OpenAiProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.OpenAI, apiKey: null),
            P2PolicyTestValues.EgressPolicy());

        var exception = await Assert.ThrowsAsync<LlmProviderCallException>(() => client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "hello world")],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None));

        Assert.Equal(LlmProviderFailureKind.Configuration, exception.FailureKind);
        Assert.False(exception.IsAvailabilityFailure);
        Assert.Contains("gpt-4o-mini", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_UsesRequestApiKeyAndBaseUrl_WhenProvided()
    {
        string? authorization = null;
        string? requestUrl = null;
        var handler = new RecordingHandler(request =>
        {
            authorization = request.Headers.Authorization?.Parameter;
            requestUrl = request.RequestUri?.ToString();

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "model": "gpt-4o-mini",
                      "choices": [
                        {
                          "message": {
                            "content": "real answer"
                          }
                        }
                      ],
                      "usage": {
                        "prompt_tokens": 12,
                        "completion_tokens": 5
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            });
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Llm:OpenAI:ApiKey"] = "settings-test-key",
            ["OpenParrot:Llm:OpenAI:BaseUrl"] = "https://settings.example.test/openai"
        }).Build();
        var client = new OpenAiProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            config,
            NullLogger<OpenAiProviderClient>.Instance,
            ProviderClientTestConnection.Scope(
                LlmProviderKind.OpenAI,
                "settings-test-key",
                "https://settings.example.test/openai"),
            P2PolicyTestValues.EgressPolicy());

        var result = await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "hello world")],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None);

        var text = Assert.IsType<TextOutput>(Assert.Single(result.Output));
        Assert.Equal("real answer", text.Text);
        Assert.Equal("settings-test-key", authorization);
        Assert.Equal("https://settings.example.test/openai", requestUrl);
    }

      [Fact]
      public async Task CompleteTurnAsync_ReturnsMockToolCall_WhenConfigured()
      {
        var config = new ConfigurationBuilder()
          .AddInMemoryCollection(new Dictionary<string, string?>
          {
            ["OpenParrot:Llm:OpenAI:MockToolCall:Name"] = "loopback_probe",
            ["OpenParrot:Llm:OpenAI:MockToolCall:ArgumentsJson"] = "{}",
            ["OpenParrot:Llm:OpenAI:MockToolCall:TriggerContains"] = "[smoke-tool]"
          })
          .Build();
        var client = new OpenAiProviderClient(
          new StubHttpClientFactory(new HttpClient(new RecordingHandler(_ => throw new InvalidOperationException("should not send")))),
          config,
          NullLogger<OpenAiProviderClient>.Instance,
          ProviderClientTestConnection.Scope(LlmProviderKind.OpenAI),
          P2PolicyTestValues.EgressPolicy());

        var result = await client.CompleteTurnAsync(new LlmTurnRequest(
          AgentId: "jarvis",
          Provider: LlmProviderKind.OpenAI,
          Model: "gpt-4o-mini",
          SystemPrompt: "You are Jarvis.",
          Messages: [new LlmMessage(LlmMessageRole.User, "[smoke-tool] run the probe")],
          Tools: [new ToolDefinition("loopback_probe", "Run smoke probe", null, "external", 5000, Command: new ExternalToolCommand("loopback_probe.sh", "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}"))],
          MaxToolIterations: 2), CancellationToken.None);

        var toolCall = Assert.IsType<ToolCallOutput>(Assert.Single(result.Output));
        Assert.False(result.IsFinal);
        Assert.Equal("loopback_probe", toolCall.ToolName);
        Assert.Equal("{}", toolCall.ArgumentsJson);
      }

      [Fact]
      public async Task CompleteTurnAsync_ReturnsFinalMockText_AfterConfiguredToolCall()
      {
        var config = new ConfigurationBuilder()
          .AddInMemoryCollection(new Dictionary<string, string?>
          {
            ["OpenParrot:Llm:OpenAI:MockToolCall:Name"] = "loopback_probe",
            ["OpenParrot:Llm:OpenAI:MockToolCall:ArgumentsJson"] = "{}",
            ["OpenParrot:Llm:OpenAI:MockToolCall:TriggerContains"] = "[smoke-tool]"
          })
          .Build();
        var client = new OpenAiProviderClient(
          new StubHttpClientFactory(new HttpClient(new RecordingHandler(_ => throw new InvalidOperationException("should not send")))),
          config,
          NullLogger<OpenAiProviderClient>.Instance,
          ProviderClientTestConnection.Scope(LlmProviderKind.OpenAI),
          P2PolicyTestValues.EgressPolicy());

        var result = await client.CompleteTurnAsync(new LlmTurnRequest(
          AgentId: "jarvis",
          Provider: LlmProviderKind.OpenAI,
          Model: "gpt-4o-mini",
          SystemPrompt: "You are Jarvis.",
          Messages:
          [
            new LlmMessage(LlmMessageRole.User, "[smoke-tool] run the probe"),
            new LlmMessage(LlmMessageRole.Tool, "{\"stdout\":\"ok\"}", ToolCallId: "call-1", Name: "loopback_probe")
          ],
          Tools: [new ToolDefinition("loopback_probe", "Run smoke probe", null, "external", 5000, Command: new ExternalToolCommand("loopback_probe.sh", "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}"))],
          MaxToolIterations: 2), CancellationToken.None);

        var text = Assert.IsType<TextOutput>(Assert.Single(result.Output));
        Assert.True(result.IsFinal);
        Assert.Contains("mock tool 'loopback_probe' completed", text.Text, StringComparison.Ordinal);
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
                      "model": "gpt-4o-mini",
                      "choices": [
                        {
                          "message": {
                            "content": "Need to check the clock.",
                            "tool_calls": [
                              {
                                "id": "call_1",
                                "function": {
                                  "name": "clock",
                                  "arguments": "{\"timezone\":\"UTC\"}"
                                }
                              }
                            ]
                          }
                        }
                      ],
                      "usage": {
                        "prompt_tokens": 12,
                        "completion_tokens": 5
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = ApiKeyConfig();

        var client = new OpenAiProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            config,
            NullLogger<OpenAiProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.OpenAI),
            P2PolicyTestValues.EgressPolicy());

        var result = await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "what time is it?")],
            Tools: [new ToolDefinition("clock", "Read time", "{\"type\":\"object\",\"properties\":{\"timezone\":{\"type\":\"string\"}}}", "builtin", 1000)],
          MaxToolIterations: 2), CancellationToken.None);

        Assert.False(result.IsFinal);
        Assert.Equal(2, result.Output.Count);
        Assert.IsType<TextOutput>(result.Output[0]);
        var toolCall = Assert.IsType<ToolCallOutput>(result.Output[1]);
        Assert.Equal("clock", toolCall.ToolName);
        Assert.Contains("timezone", toolCall.ArgumentsJson, StringComparison.Ordinal);
        Assert.NotNull(requestBody);
        Assert.Contains("\"tools\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"clock\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"system\"", requestBody!, StringComparison.Ordinal);
    }

      [Fact]
      public async Task CompleteTurnAsync_EmitsMultimodalContent_ForUserAttachments()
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
                "model": "gpt-4o-mini",
                "choices": [
                {
                  "message": {
                  "content": "Image received."
                  }
                }
                ],
                "usage": {
                "prompt_tokens": 12,
                "completion_tokens": 5
                }
              }
              """,
              Encoding.UTF8,
              "application/json")
          };
        });

        var config = ApiKeyConfig();

        var client = new OpenAiProviderClient(
          new StubHttpClientFactory(new HttpClient(handler)),
          config,
          NullLogger<OpenAiProviderClient>.Instance,
          ProviderClientTestConnection.Scope(LlmProviderKind.OpenAI),
          P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
          AgentId: "jarvis",
          Provider: LlmProviderKind.OpenAI,
          Model: "gpt-4o-mini",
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
        Assert.Contains("\"type\":\"image_url\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("data:image/png;base64,aGVsbG8=", requestBody!, StringComparison.Ordinal);
      }

      [Fact]
      public async Task CompleteTurnAsync_ResolvesStorageBackedAttachmentPayloads()
      {
        var attachmentPath = Path.Combine(Path.GetTempPath(), $"openparrot-attachment-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(attachmentPath, "hello"u8.ToArray());

        try
        {
          string? requestBody = null;
          var handler = new RecordingHandler(async request =>
          {
            requestBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
              Content = new StringContent("""{"model":"gpt-4o-mini","choices":[{"message":{"content":"ok"}}],"usage":{"prompt_tokens":12,"completion_tokens":5}}""", Encoding.UTF8, "application/json")
            };
          });

          var config = ApiKeyConfig();

          var client = new OpenAiProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            config,
            NullLogger<OpenAiProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.OpenAI),
            P2PolicyTestValues.EgressPolicy());

          await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            SystemPrompt: "You are Jarvis.",
            Messages:
            [
              new LlmMessage(LlmMessageRole.User, "Describe this image", Attachments:
              [
                new MessageAttachment("att-2", AttachmentKind.Image, "image/png", null, "diagram.png", 5, attachmentPath)
              ])
            ],
            Tools: [],
            MaxToolIterations: 2), CancellationToken.None);

          Assert.NotNull(requestBody);
          Assert.Contains("data:image/png;base64,aGVsbG8=", requestBody!, StringComparison.Ordinal);
        }
        finally
        {
          File.Delete(attachmentPath);
        }
      }

      [Fact]
      public async Task CompleteTurnAsync_UsesTranscriptFallback_ForUnsupportedAudioFormats()
      {
        string? requestBody = null;
        var handler = new RecordingHandler(async request =>
        {
          requestBody = await request.Content!.ReadAsStringAsync();
          return new HttpResponseMessage(HttpStatusCode.OK)
          {
            Content = new StringContent("""{"model":"gpt-4o-mini","choices":[{"message":{"content":"ok"}}],"usage":{"prompt_tokens":12,"completion_tokens":5}}""", Encoding.UTF8, "application/json")
          };
        });

        var config = ApiKeyConfig();

        var client = new OpenAiProviderClient(
          new StubHttpClientFactory(new HttpClient(handler)),
          config,
          NullLogger<OpenAiProviderClient>.Instance,
          ProviderClientTestConnection.Scope(LlmProviderKind.OpenAI),
          P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
          AgentId: "jarvis",
          Provider: LlmProviderKind.OpenAI,
          Model: "gpt-4o-mini",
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
        Assert.DoesNotContain("input_audio", requestBody!, StringComparison.Ordinal);
      }

      [Fact]
      public async Task CompleteTurnAsync_IncludesAssistantToolCalls_WhenContinuingAfterToolExecution()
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
                "model": "gpt-5.4-mini",
                "choices": [
                {
                  "message": {
                  "content": "Weather result."
                  }
                }
                ],
                "usage": {
                "prompt_tokens": 40,
                "completion_tokens": 10
                }
              }
              """,
              Encoding.UTF8,
              "application/json")
          };
        });

        var config = ApiKeyConfig();

        var client = new OpenAiProviderClient(
          new StubHttpClientFactory(new HttpClient(handler)),
          config,
          NullLogger<OpenAiProviderClient>.Instance,
          ProviderClientTestConnection.Scope(LlmProviderKind.OpenAI),
          P2PolicyTestValues.EgressPolicy());

        var result = await client.CompleteTurnAsync(new LlmTurnRequest(
          AgentId: "jarvis",
          Provider: LlmProviderKind.OpenAI,
          Model: "gpt-5.4-mini",
          SystemPrompt: "You are Jarvis.",
          Messages:
          [
            new LlmMessage(LlmMessageRole.User, "Gib mir bitte die wetter vorhersage für kasing"),
            new LlmMessage(
              LlmMessageRole.Assistant,
              string.Empty,
              ToolCalls:
              [
                new LlmToolCall("call_weather", "file_read", "{\"path\":\"skills/weather-forecast.md\"}")
              ]),
            new LlmMessage(
              LlmMessageRole.Tool,
              "{\"path\":\"/workspace/skills/weather-forecast.md\",\"content\":\"Use web_fetch\"}",
              ToolCallId: "call_weather",
              Name: "file_read")
          ],
          Tools: [new ToolDefinition("file_read", "Read file", "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}", "builtin", 1000)],
          MaxToolIterations: 2), CancellationToken.None);

        Assert.True(result.IsFinal);
        Assert.NotNull(requestBody);
        Assert.Contains("\"tool_calls\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"call_weather\"", requestBody!, StringComparison.Ordinal);
        Assert.Contains("\"tool_call_id\":\"call_weather\"", requestBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("\"role\":\"tool\",\"content\":\"{\\\"path\\\":\\\"/workspace/skills/weather-forecast.md\\\",\\\"content\\\":\\\"Use web_fetch\\\"}\",\"tool_call_id\":\"call_weather\",\"name\":\"file_read\"", requestBody!, StringComparison.Ordinal);
      }

    private static IConfiguration ApiKeyConfig() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Llm:OpenAI:ApiKey"] = "test-key"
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
