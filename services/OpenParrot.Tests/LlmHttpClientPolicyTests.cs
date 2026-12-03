using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class LlmHttpClientPolicyTests
{
    [Theory]
    [InlineData(LlmProviderKind.OpenAI, 300)]
    [InlineData(LlmProviderKind.OpenRouter, 300)]
    [InlineData(LlmProviderKind.Claude, 300)]
    [InlineData(LlmProviderKind.Gemini, 300)]
    [InlineData(LlmProviderKind.LMStudio, 300)]
    [InlineData(LlmProviderKind.Ollama, 180)]
    public void ResolveTimeout_UsesExplicitProviderDefaults(LlmProviderKind provider, int expectedSeconds)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), LlmHttpClientPolicy.ResolveTimeout(config, provider));
    }

    [Fact]
    public void ResolveTimeout_PrefersProviderOverride_ThenGlobalOverride_AndClamps()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Llm:HttpTimeoutSeconds"] = "240",
                ["OpenParrot:Llm:OpenRouter:TimeoutSeconds"] = "420",
                ["OpenParrot:Llm:Claude:TimeoutSeconds"] = "99999"
            })
            .Build();

        Assert.Equal(TimeSpan.FromSeconds(420), LlmHttpClientPolicy.ResolveTimeout(config, LlmProviderKind.OpenRouter));
        Assert.Equal(TimeSpan.FromSeconds(240), LlmHttpClientPolicy.ResolveTimeout(config, LlmProviderKind.OpenAI));
        Assert.Equal(TimeSpan.FromSeconds(3600), LlmHttpClientPolicy.ResolveTimeout(config, LlmProviderKind.Claude));
    }

    [Fact]
    public async Task OpenRouter_UsesProviderOutboundClient_AndReturnsActionableTimeout()
    {
        var httpClient = new HttpClient(new TimeoutHandler());
        var httpFactory = new RecordingHttpClientFactory(httpClient);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Llm:OpenRouter:TimeoutSeconds"] = "420",
                ["OpenParrot:Llm:OpenRouter:ApiKey"] = "test-key"
            })
            .Build();
        var client = new OpenRouterProviderClient(
            httpFactory,
            config,
            NullLogger<OpenRouterProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.OpenRouter),
            P2PolicyTestValues.EgressPolicy());

        var exception = await Assert.ThrowsAsync<LlmProviderTimeoutException>(() => client.CompleteTurnAsync(
            new LlmTurnRequest(
                AgentId: "scribe",
                Provider: LlmProviderKind.OpenRouter,
                Model: "openai/gpt-5",
                SystemPrompt: "Work carefully.",
                Messages: [new LlmMessage(LlmMessageRole.User, "Analyze the repository")],
                Tools: [],
                MaxToolIterations: 2),
            CancellationToken.None));

        Assert.Equal(LlmProviderKind.OpenRouter, httpFactory.LastProvider);
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", httpFactory.LastTargetUrl);
        Assert.Equal(LlmProviderKind.OpenRouter, exception.Provider);
        Assert.Equal("openai/gpt-5", exception.Model);
        Assert.Equal(TimeSpan.FromSeconds(420), exception.Timeout);
        Assert.Contains("OpenParrot:Llm:OpenRouter:TimeoutSeconds", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenRouter_PreservesUserCancellation_WithoutClassifyingItAsProviderFailure()
    {
        var httpClient = new HttpClient(new UserCancellationHandler());
        var httpFactory = new RecordingHttpClientFactory(httpClient);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Llm:OpenRouter:ApiKey"] = "test-key"
        }).Build();
        var client = new OpenRouterProviderClient(
            httpFactory,
            config,
            NullLogger<OpenRouterProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.OpenRouter),
            P2PolicyTestValues.EgressPolicy());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CompleteTurnAsync(
            new LlmTurnRequest(
                AgentId: "scribe",
                Provider: LlmProviderKind.OpenRouter,
                Model: "openai/gpt-5",
                SystemPrompt: "Work carefully.",
                Messages: [new LlmMessage(LlmMessageRole.User, "Analyze the repository")],
                Tools: [],
                MaxToolIterations: 2),
            cancellation.Token));

        Assert.IsNotType<LlmProviderCallException>(exception);
    }

    private sealed class RecordingHttpClientFactory(HttpClient client) : IProviderOutboundClientFactory
    {
        public LlmProviderKind? LastProvider { get; private set; }
        public string? LastTargetUrl { get; private set; }

        public HttpClient CreateClient(LlmProviderKind provider, string targetUrl)
        {
            LastProvider = provider;
            LastTargetUrl = targetUrl;
            return client;
        }
    }

    private sealed class TimeoutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new OperationCanceledException(
                "simulated provider timeout",
                new TimeoutException("simulated provider timeout")));
    }

    private sealed class UserCancellationHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromCanceled<HttpResponseMessage>(cancellationToken);
    }
}
