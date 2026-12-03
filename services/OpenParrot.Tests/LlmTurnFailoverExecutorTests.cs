using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Llm;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Pricing;
using Xunit;

namespace OpenParrot.Tests;

public sealed class LlmTurnFailoverExecutorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteAsync_ReturnsPricingForTheSuccessfulProvider(bool failover)
    {
        const string model = "openai/gpt-6-luna";
        var openRouter = new ScriptedClient(LlmProviderKind.OpenRouter,
            _ => Task.FromResult(new LlmTurnResult("OpenRouter", model, [new TextOutput("done")], true, 1_867_964, 37_200)));
        var ollama = new ScriptedClient(LlmProviderKind.Ollama,
            _ => Task.FromException<LlmTurnResult>(AvailabilityFailure(LlmProviderKind.Ollama, "llama3.2")));
        using var http = new HttpClient(new PricingRuntimeHandler());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:SettingsBaseUrl"] = "http://settings.test"
        }).Build();
        var executor = new LlmTurnFailoverExecutor(new TestProviderFactory([openRouter, ollama]),
            new RouteSettingsClient(configuration, new StubHttpClientFactory(http), NullLogger<RouteSettingsClient>.Instance), NullLogger.Instance);
        var agent = failover
            ? RuntimeConfig() with { SecondaryProvider = LlmProviderKind.OpenRouter, SecondaryModel = model }
            : RuntimeConfig() with { Provider = LlmProviderKind.OpenRouter, Model = model };
        var turn = await executor.CompleteAsync(agent, Request(), null, null, default);
        Assert.Equal(failover, turn.SuccessfulAttempt.IsSecondary);
        Assert.Equal(LlmProviderKind.OpenRouter, turn.ProviderRuntime!.Provider);
        Assert.Equal(0.205396m, ProviderRateCard.EstimateCost(turn.Result.Provider, turn.Result.Model,
            turn.Result.InputTokens, turn.Result.OutputTokens, modelPricing: turn.ProviderRuntime.ModelPricing));
    }

    private sealed class PricingRuntimeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var provider = request.RequestUri!.AbsolutePath.EndsWith("OpenRouter", StringComparison.Ordinal)
                ? LlmProviderKind.OpenRouter : LlmProviderKind.Ollama;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new ProviderRuntimeSettingsRecord(provider, true, ["openai/gpt-6-luna"],
                    [new("openai/gpt-6-luna", provider == LlmProviderKind.OpenRouter ? 0.1m : 99m, 0.5m)], null))
            });
        }
    }

    [Fact]
    public async Task CompleteAsync_FailsOverOnce_ThenRetriesPrimaryOnNextTurn()
    {
        var primary = new ScriptedClient(
            LlmProviderKind.Ollama,
            _ => Task.FromException<LlmTurnResult>(AvailabilityFailure(LlmProviderKind.Ollama, "llama3.2")),
            _ => Task.FromResult(Result("Ollama", "llama3.2", "primary recovered")));
        var secondary = new ScriptedClient(
            LlmProviderKind.OpenRouter,
            _ => Task.FromResult(Result("OpenRouter", "openai/gpt-test", "secondary answer")));
        var executor = CreateExecutor(primary, secondary);
        var config = RuntimeConfig() with
        {
            SecondaryProvider = LlmProviderKind.OpenRouter,
            SecondaryModel = "openai/gpt-test"
        };
        var starts = new List<LlmTurnAttempt>();
        var failures = new List<LlmTurnAttempt>();

        var first = await executor.CompleteAsync(
            config,
            Request(),
            (attempt, _) => { starts.Add(attempt); return Task.CompletedTask; },
            (attempt, _, _) => { failures.Add(attempt); return Task.CompletedTask; },
            CancellationToken.None);
        var second = await executor.CompleteAsync(config, Request(), null, null, CancellationToken.None);

        Assert.Equal("OpenRouter", first.Result.Provider);
        Assert.True(first.SuccessfulAttempt.IsSecondary);
        Assert.Equal("Ollama", second.Result.Provider);
        Assert.False(second.SuccessfulAttempt.IsSecondary);
        Assert.Equal(2, primary.CallCount);
        Assert.Equal(1, secondary.CallCount);
        Assert.Collection(starts,
            attempt => Assert.Equal(LlmProviderKind.Ollama, attempt.Provider),
            attempt => Assert.Equal(LlmProviderKind.OpenRouter, attempt.Provider));
        Assert.Single(failures);
    }

    [Fact]
    public async Task CompleteAsync_DoesNotFailOver_ForNonAvailabilityFailure()
    {
        var primaryFailure = new LlmProviderCallException(
            LlmProviderKind.Ollama,
            "llama3.2",
            LlmProviderFailureKind.Request,
            "bad request",
            HttpStatusCode.BadRequest);
        var primary = new ScriptedClient(
            LlmProviderKind.Ollama,
            _ => Task.FromException<LlmTurnResult>(primaryFailure));
        var secondary = new ScriptedClient(
            LlmProviderKind.OpenRouter,
            _ => Task.FromResult(Result("OpenRouter", "openai/gpt-test", "secondary answer")));
        var executor = CreateExecutor(primary, secondary);
        var config = RuntimeConfig() with
        {
            SecondaryProvider = LlmProviderKind.OpenRouter,
            SecondaryModel = "openai/gpt-test"
        };

        var thrown = await Assert.ThrowsAsync<LlmProviderCallException>(() =>
            executor.CompleteAsync(config, Request(), null, null, CancellationToken.None));

        Assert.Same(primaryFailure, thrown);
        Assert.Equal(0, secondary.CallCount);
    }

    [Fact]
    public async Task CompleteAsync_DoesNotDiscloseTurnToSecondary_ForQuarantinedProviderOrigin()
    {
        var brokerHandler = new QuarantinedConnectionHandler();
        using var brokerClient = new HttpClient(brokerHandler);
        var brokerConfiguration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["OpenParrot:EgressBaseUrl"] = "https://egress.internal"
            }).Build();
        var primary = new EgressProviderClient(
            LlmProviderKind.OpenAI,
            new RouteEgressClient(brokerConfiguration, new StubHttpClientFactory(brokerClient)));
        var secondary = new ScriptedClient(
            LlmProviderKind.OpenRouter,
            _ => Task.FromResult(Result("OpenRouter", "openai/gpt-test", "secondary answer")));
        var executor = CreateExecutor(primary, secondary);
        var config = new AgentRuntimeConfig(LlmProviderKind.OpenAI, "gpt-test", [], 3, [])
        {
            SecondaryProvider = LlmProviderKind.OpenRouter,
            SecondaryModel = "openai/gpt-test"
        };
        var request = new LlmTurnRequest(
            "private-agent",
            LlmProviderKind.OpenAI,
            "gpt-test",
            "private system prompt",
            [new LlmMessage(LlmMessageRole.User, "private user prompt")],
            [],
            3);

        var thrown = await Assert.ThrowsAsync<LlmProviderCallException>(() =>
            executor.CompleteAsync(config, request, null, null, CancellationToken.None));

        Assert.Equal(LlmProviderFailureKind.Configuration, thrown.FailureKind);
        Assert.Equal(HttpStatusCode.BadRequest, thrown.StatusCode);
        Assert.Single(brokerHandler.RequestBodies);
        Assert.Contains("private user prompt", brokerHandler.RequestBodies[0], StringComparison.Ordinal);
        Assert.Empty(secondary.Requests);
    }

    [Fact]
    public async Task CompleteAsync_PropagatesPrimaryFailure_WhenSecondaryIsNotConfigured()
    {
        var primary = new ScriptedClient(
            LlmProviderKind.Ollama,
            _ => Task.FromException<LlmTurnResult>(AvailabilityFailure(LlmProviderKind.Ollama, "llama3.2")));
        var executor = CreateExecutor(primary);

        var thrown = await Assert.ThrowsAsync<LlmProviderCallException>(() =>
            executor.CompleteAsync(RuntimeConfig(), Request(), null, null, CancellationToken.None));

        Assert.True(thrown.IsAvailabilityFailure);
    }

    [Fact]
    public async Task CompleteAsync_ReportsBothFailures_WhenSecondaryAlsoFails()
    {
        var primary = new ScriptedClient(
            LlmProviderKind.Ollama,
            _ => Task.FromException<LlmTurnResult>(AvailabilityFailure(LlmProviderKind.Ollama, "llama3.2")));
        var secondary = new ScriptedClient(
            LlmProviderKind.OpenRouter,
            _ => Task.FromException<LlmTurnResult>(AvailabilityFailure(LlmProviderKind.OpenRouter, "openai/gpt-test")));
        var executor = CreateExecutor(primary, secondary);
        var config = RuntimeConfig() with
        {
            SecondaryProvider = LlmProviderKind.OpenRouter,
            SecondaryModel = "openai/gpt-test"
        };

        var thrown = await Assert.ThrowsAsync<LlmFailoverExhaustedException>(() =>
            executor.CompleteAsync(config, Request(), null, null, CancellationToken.None));

        Assert.Equal(LlmProviderKind.Ollama, thrown.PrimaryAttempt.Provider);
        Assert.Equal(LlmProviderKind.OpenRouter, thrown.SecondaryAttempt.Provider);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public void AvailabilityStatusClassification_MatchesFailoverPolicy(HttpStatusCode statusCode, bool expected)
    {
        Assert.Equal(expected, LlmProviderFailures.IsAvailabilityStatus(statusCode));
    }

    private static LlmTurnFailoverExecutor CreateExecutor(params ILlmProviderClient[] clients)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var settingsClient = new RouteSettingsClient(
            configuration,
            new StubHttpClientFactory(),
            NullLogger<RouteSettingsClient>.Instance);
        return new LlmTurnFailoverExecutor(
            new TestProviderFactory(clients),
            settingsClient,
            NullLogger.Instance);
    }

    private static AgentRuntimeConfig RuntimeConfig() =>
        new(LlmProviderKind.Ollama, "llama3.2", [], 3, []);

    private static LlmTurnRequest Request() => new(
        "agent",
        LlmProviderKind.Ollama,
        "llama3.2",
        "system",
        [new LlmMessage(LlmMessageRole.User, "hello")],
        [],
        3);

    private static LlmTurnResult Result(string provider, string model, string text) =>
        new(provider, model, [new TextOutput(text)], true, 5, 2);

    private static LlmProviderCallException AvailabilityFailure(LlmProviderKind provider, string model) =>
        new(provider, model, LlmProviderFailureKind.Availability, "provider unavailable");

    private sealed class TestProviderFactory(IEnumerable<ILlmProviderClient> clients) : ILlmProviderFactory
    {
        private readonly Dictionary<LlmProviderKind, ILlmProviderClient> _clients = clients.ToDictionary(client => client.Provider);

        public ILlmProviderClient Resolve(LlmProviderKind provider) => _clients[provider];
    }

    private sealed class ScriptedClient(
        LlmProviderKind provider,
        params Func<LlmTurnRequest, Task<LlmTurnResult>>[] steps) : ILlmProviderClient
    {
        private int _nextStep;
        public LlmProviderKind Provider { get; } = provider;
        public int CallCount { get; private set; }
        public List<LlmTurnRequest> Requests { get; } = [];

        public Task<LlmTurnResult> CompleteTurnAsync(LlmTurnRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            Requests.Add(request);
            return steps[_nextStep++](request);
        }
    }

    private sealed class StubHttpClientFactory(HttpClient? client = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name = "") => client ?? new();
    }

    private sealed class QuarantinedConnectionHandler : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new EgressProviderCompletionResponse(
                    null,
                    new EgressFailure(
                        "settings_runtime_rejected",
                        EgressFailureKind.Configuration,
                        "The Settings runtime configuration was rejected.",
                        (int)HttpStatusCode.BadRequest)))
            };
        }
    }
}
