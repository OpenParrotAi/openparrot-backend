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

public sealed class OpenRouterProviderClientTests
{
    [Fact]
    public async Task CompleteTurnAsync_ClassifiesMalformedSuccessResponse_AsNonAvailabilityFailure()
    {
        var client = CreateClient(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not-json", Encoding.UTF8, "application/json")
        }));

        var exception = await Assert.ThrowsAsync<LlmProviderCallException>(() =>
            client.CompleteTurnAsync(CreateRequest([new LlmMessage(LlmMessageRole.User, "hello")]), CancellationToken.None));

        Assert.Equal(LlmProviderFailureKind.Response, exception.FailureKind);
        Assert.False(exception.IsAvailabilityFailure);
    }

    [Fact]
    public async Task CompleteTurnAsync_EmitsFileContent_ForInlinePdfAttachment()
    {
        string? requestBody = null;
        var client = CreateClient(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return OkResponse();
        });

        await client.CompleteTurnAsync(CreateRequest(
        [
            new LlmMessage(LlmMessageRole.User, "Summarize this report", Attachments:
            [
                new MessageAttachment("att-pdf", AttachmentKind.Document, "application/pdf", "aGVsbG8=", "report.pdf", 5)
            ])
        ]), CancellationToken.None);

        using var document = JsonDocument.Parse(Assert.IsType<string>(requestBody));
        var content = document.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, content.ValueKind);
        Assert.Equal(2, content.GetArrayLength());
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Equal("Summarize this report", content[0].GetProperty("text").GetString());
        Assert.Equal("file", content[1].GetProperty("type").GetString());
        Assert.Equal("report.pdf", content[1].GetProperty("file").GetProperty("filename").GetString());
        Assert.Equal("data:application/pdf;base64,aGVsbG8=", content[1].GetProperty("file").GetProperty("file_data").GetString());
        Assert.DoesNotContain("Unsupported attachments were omitted", requestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_ResolvesStorageBackedPdf_AsStructuredOnlyContent()
    {
        var attachmentPath = Path.Combine(Path.GetTempPath(), $"openparrot-openrouter-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(attachmentPath, "hello"u8.ToArray());

        try
        {
            string? requestBody = null;
            var client = CreateClient(async request =>
            {
                requestBody = await request.Content!.ReadAsStringAsync();
                return OkResponse();
            });

            await client.CompleteTurnAsync(CreateRequest(
            [
                new LlmMessage(LlmMessageRole.User, string.Empty, Attachments:
                [
                    new MessageAttachment("att-stored", AttachmentKind.Document, "application/pdf", null, "stored.pdf", 5, attachmentPath)
                ])
            ]), CancellationToken.None);

            using var document = JsonDocument.Parse(Assert.IsType<string>(requestBody));
            var content = document.RootElement.GetProperty("messages")[1].GetProperty("content");
            Assert.Equal(JsonValueKind.Array, content.ValueKind);
            Assert.Equal(1, content.GetArrayLength());
            Assert.Equal("file", content[0].GetProperty("type").GetString());
            Assert.Equal("stored.pdf", content[0].GetProperty("file").GetProperty("filename").GetString());
            Assert.Equal("data:application/pdf;base64,aGVsbG8=", content[0].GetProperty("file").GetProperty("file_data").GetString());
        }
        finally
        {
            File.Delete(attachmentPath);
        }
    }

    [Fact]
    public async Task CompleteTurnAsync_EmitsOmissionNotice_WhenPdfPayloadCannotBeResolved()
    {
        string? requestBody = null;
        var client = CreateClient(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return OkResponse();
        });

        await client.CompleteTurnAsync(CreateRequest(
        [
            new LlmMessage(LlmMessageRole.User, "Review this", Attachments:
            [
                new MessageAttachment("att-missing", AttachmentKind.Document, "application/pdf", null, "missing.pdf", null, "/nonexistent/openparrot/missing.pdf")
            ])
        ]), CancellationToken.None);

        Assert.NotNull(requestBody);
        Assert.Contains("Unsupported attachments were omitted", requestBody, StringComparison.Ordinal);
        Assert.Contains("missing.pdf", requestBody, StringComparison.Ordinal);
        Assert.DoesNotContain("\"type\":\"file\"", requestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_PreservesImageContentSerialization()
    {
        string? requestBody = null;
        var client = CreateClient(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return OkResponse();
        });

        await client.CompleteTurnAsync(CreateRequest(
        [
            new LlmMessage(LlmMessageRole.User, "Describe this image", Attachments:
            [
                new MessageAttachment("att-image", AttachmentKind.Image, "image/png", "aGVsbG8=", "diagram.png", 5)
            ])
        ]), CancellationToken.None);

        using var document = JsonDocument.Parse(Assert.IsType<string>(requestBody));
        var content = document.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal("image_url", content[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,aGVsbG8=", content[1].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public async Task CompleteTurnAsync_PreservesToolsAndParsesToolCalls()
    {
        string? requestBody = null;
        var client = CreateClient(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"model":"openai/gpt-5","choices":[{"message":{"content":null,"tool_calls":[{"id":"call-1","function":{"name":"clock","arguments":"{\"timezone\":\"UTC\"}"}}],"reasoning_details":[{"type":"reasoning.encrypted","data":"opaque-state"}]}}],"usage":{"prompt_tokens":1,"completion_tokens":1}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var result = await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.OpenRouter,
            Model: "openai/gpt-5",
            SystemPrompt: "You are Jarvis.",
            Messages: [new LlmMessage(LlmMessageRole.User, "What time is it?")],
            Tools: [new ToolDefinition("clock", "Read time", "{\"type\":\"object\",\"properties\":{\"timezone\":{\"type\":\"string\"}}}", "builtin", 1000)],
            MaxToolIterations: 2), CancellationToken.None);

        var toolCall = Assert.IsType<ToolCallOutput>(Assert.Single(result.Output));
        Assert.False(result.IsFinal);
        Assert.Equal("call-1", toolCall.ToolCallId);
        Assert.Equal("clock", toolCall.ToolName);
        Assert.Contains("timezone", toolCall.ArgumentsJson, StringComparison.Ordinal);
        Assert.Contains("opaque-state", result.ProviderContinuationJson, StringComparison.Ordinal);
        Assert.Contains("\"tools\"", Assert.IsType<string>(requestBody), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteTurnAsync_PreservesReasoningDetails_OnToolContinuationRequest()
    {
        string? requestBody = null;
        var client = CreateClient(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return OkResponse();
        });

        await client.CompleteTurnAsync(CreateRequest(
        [
            new LlmMessage(LlmMessageRole.User, "What time is it?"),
            new LlmMessage(
                LlmMessageRole.Assistant,
                string.Empty,
                ToolCalls: [new LlmToolCall("call-1", "clock", "{\"timezone\":\"UTC\"}")],
                ProviderContinuationJson: "[{\"type\":\"reasoning.encrypted\",\"data\":\"opaque-state\"}]"),
            new LlmMessage(LlmMessageRole.Tool, "{\"time\":\"12:00\"}", ToolCallId: "call-1", Name: "clock")
        ]), CancellationToken.None);

        using var document = JsonDocument.Parse(Assert.IsType<string>(requestBody));
        var assistant = document.RootElement.GetProperty("messages")[2];
        Assert.Equal("opaque-state", assistant.GetProperty("reasoning_details")[0].GetProperty("data").GetString());
    }

    private static OpenRouterProviderClient CreateClient(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Llm:OpenRouter:ApiKey"] = "test-key"
        }).Build();
        return new OpenRouterProviderClient(
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(handler))),
            config,
            NullLogger<OpenRouterProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.OpenRouter),
            P2PolicyTestValues.EgressPolicy());
    }

    private static LlmTurnRequest CreateRequest(IReadOnlyList<LlmMessage> messages)
    {
        return new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.OpenRouter,
            Model: "openai/gpt-5",
            SystemPrompt: "You are Jarvis.",
            Messages: messages,
            Tools: [],
            MaxToolIterations: 2);
    }

    private static HttpResponseMessage OkResponse()
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"model":"openai/gpt-5","choices":[{"message":{"content":"ok"}}],"usage":{"prompt_tokens":1,"completion_tokens":1}}""",
                Encoding.UTF8,
                "application/json")
        };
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
