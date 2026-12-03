using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Llm;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class HistoryCompressionFailoverTests
{
    [Fact]
    public async Task ProcessAsync_RetriesPrimaryForEachChunk_AndAttributesCompletionToEffectiveProvider()
    {
        var operationId = "compression-failover";
        var longMessage = new string('x', 70_000);
        var source = new HistoryCompressionSource(
            new HistoryCompressionOperation(
                operationId,
                "jarvis",
                "user-1",
                ChannelKind.App,
                HistoryCompressionStatus.Queued,
                2,
                2,
                0,
                DateTimeOffset.UtcNow),
            null,
            null,
            [
                Message("m-1", longMessage, 1),
                Message("m-2", longMessage, 2)
            ],
            [],
            40_000,
            30_000);
        var handler = new RecordingHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get
                && request.RequestUri?.AbsolutePath == $"/api/history-compressions/{operationId}/source")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(source)
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { ok = true })
            });
        });
        var httpFactory = new StubHttpClientFactory(new HttpClient(handler));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:SessionBaseUrl"] = "http://session",
                ["OpenParrot:RouteBaseUrl"] = "http://route",
                ["OpenParrot:Security:InternalApiKey"] = "unit-test-internal-api-key-6c8a1e4f9b2d7530"
            })
            .Build();
        var providerFactory = new RecordingProviderFactory();
        var processor = new HistoryCompressionProcessor(
            httpFactory,
            configuration,
            providerFactory,
            new RouteSettingsClient(configuration, httpFactory, NullLogger<RouteSettingsClient>.Instance),
            NullLogger<HistoryCompressionProcessor>.Instance);
        var runtime = new AgentRuntimeConfig(LlmProviderKind.Ollama, "local-model", [], 1, [])
        {
            SecondaryProvider = LlmProviderKind.OpenRouter,
            SecondaryModel = "openai/gpt-4o-mini"
        };

        await processor.ProcessAsync(new AgentRequest(
            "jarvis",
            "user-1",
            string.Empty,
            ChannelKind.App,
            DateTimeOffset.UtcNow,
            Purpose: AgentRequestPurpose.HistoryCompression,
            HistoryCompressionOperationId: operationId), runtime, CancellationToken.None);

        Assert.Equal(
            [LlmProviderKind.Ollama, LlmProviderKind.OpenRouter, LlmProviderKind.Ollama, LlmProviderKind.OpenRouter],
            providerFactory.Requests.Select(request => request.Provider).ToArray());
        var completion = Assert.Single(handler.Requests, request =>
            request.Path == $"/api/history-compressions/{operationId}/complete");
        Assert.Contains("\"provider\":\"OpenRouter\"", completion.Body, StringComparison.Ordinal);
        Assert.Contains("\"model\":\"openai/gpt-4o-mini\"", completion.Body, StringComparison.Ordinal);
        Assert.Equal(2, handler.Requests.Count(request => request.Path == "/api/usage"));
        Assert.Equal(2, handler.Requests.Count(request =>
            request.Path.Contains("/steps", StringComparison.Ordinal)
            && request.Body.Contains("\"status\":\"failed\"", StringComparison.Ordinal)));
    }

    private static SessionMessage Message(string id, string content, long sequence) => new(
        id,
        "user-1",
        content,
        ChannelKind.App,
        DateTimeOffset.UtcNow,
        Role: SessionMessageRole.User,
        Kind: SessionMessageKind.User,
        SequenceId: sequence);

    private sealed class RecordingProviderFactory : ILlmProviderFactory
    {
        private int _secondaryCalls;
        public List<LlmTurnRequest> Requests { get; } = [];

        public ILlmProviderClient Resolve(LlmProviderKind provider) => new Client(this, provider);

        private sealed class Client(RecordingProviderFactory owner, LlmProviderKind provider) : ILlmProviderClient
        {
            public LlmProviderKind Provider { get; } = provider;

            public Task<LlmTurnResult> CompleteTurnAsync(LlmTurnRequest request, CancellationToken cancellationToken)
            {
                owner.Requests.Add(request);
                if (Provider == LlmProviderKind.Ollama)
                {
                    return Task.FromException<LlmTurnResult>(new LlmProviderCallException(
                        Provider,
                        request.Model,
                        LlmProviderFailureKind.Availability,
                        "local endpoint unavailable"));
                }

                owner._secondaryCalls++;
                var summary = owner._secondaryCalls == 1 ? "brief" : "final brief";
                return Task.FromResult(new LlmTurnResult(
                    Provider.ToString(),
                    request.Model,
                    [new TextOutput(summary)],
                    true,
                    100,
                    3));
            }
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name = "") => client;
    }

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<(string Path, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri?.AbsolutePath ?? string.Empty, body));
            return await responder(request, cancellationToken);
        }
    }
}
