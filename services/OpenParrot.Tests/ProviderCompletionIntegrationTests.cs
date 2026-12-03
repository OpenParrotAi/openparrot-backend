using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Egress.Llm;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ProviderCompletionIntegrationTests
{
    private const string SettingsCredential = "settings-runtime-credential-8f12c9";
    private const string PoisonConfigurationCredential = "configuration-credential-must-not-be-used";

    [Theory]
    [InlineData(LlmProviderKind.OpenAI)]
    [InlineData(LlmProviderKind.Claude)]
    [InlineData(LlmProviderKind.Gemini)]
    [InlineData(LlmProviderKind.LMStudio)]
    [InlineData(LlmProviderKind.Ollama)]
    [InlineData(LlmProviderKind.OpenRouter)]
    public async Task CompleteAsync_UsesOneAtomicConnectionAndOnlyTheSelectedRealAdapter(
        LlmProviderKind provider)
    {
        var baseUrl = ProviderOriginPolicy.GetBuiltInDefaultBaseUrl(provider);
        var credential = ProviderOriginPolicy.SupportsOptionalCredentials(provider) ? null : SettingsCredential;
        var connection = new ProviderRuntimeConnectionRecord(
            Provider: provider,
            BaseUrl: baseUrl,
            CredentialOrigin: ProviderOriginPolicy.GetCanonicalOrigin(baseUrl),
            ApiKey: credential,
            ApiKeyState: credential is null
                ? ProviderCredentialState.Missing
                : ProviderCredentialState.Present,
            UpdatedAt: new DateTimeOffset(2026, 8, 31, 12, 0, 0, TimeSpan.Zero));
        var settings = new AtomicSettingsConnectionStub(connection);
        var outbound = new RecordingProviderOutboundFactory(provider, SuccessResponse(provider));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"OpenParrot:Llm:{provider}:ApiKey"] = PoisonConfigurationCredential,
            [$"OpenParrot:Llm:{provider}:BaseUrl"] = "https://configuration-origin.invalid/should-not-be-used"
        }).Build();
        var connectionScope = new ProviderConnectionScope();
        var completion = new ProviderCompletionService(
            settings,
            connectionScope,
            CreateRealAdapters(outbound, configuration, connectionScope),
            configuration);
        var request = new EgressProviderCompletionRequest(new LlmTurnRequest(
            AgentId: "authorization-test-agent",
            Provider: provider,
            Model: ModelFor(provider),
            SystemPrompt: "Return the integration response.",
            Messages: [new LlmMessage(LlmMessageRole.User, "hello")],
            Tools: [],
            MaxToolIterations: 1,
            MaxOutputTokens: 64));

        var serializedTurn = JsonSerializer.Serialize(request);
        Assert.DoesNotContain("apiKey", serializedTurn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("baseUrl", serializedTurn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SettingsCredential, serializedTurn, StringComparison.Ordinal);
        Assert.DoesNotContain(baseUrl, serializedTurn, StringComparison.Ordinal);

        var response = await completion.CompleteAsync(request, CancellationToken.None);

        Assert.Null(response.Failure);
        var result = Assert.IsType<LlmTurnResult>(response.Result);
        Assert.Equal(provider.ToString(), result.Provider);
        Assert.Equal(ModelFor(provider), result.Model);
        Assert.True(result.IsFinal);
        Assert.Equal("completion-ok", Assert.IsType<TextOutput>(Assert.Single(result.Output)).Text);

        Assert.Equal(1, settings.ProviderConnectionReads);
        Assert.Equal(provider, settings.RequestedProvider);
        Assert.Equal(1, outbound.ClientCreations);
        Assert.Single(outbound.Requests);
        Assert.Equal(provider, outbound.CreatedForProvider);
        Assert.Equal(ExpectedTarget(provider, baseUrl, ModelFor(provider)), outbound.CreatedForTarget);
        Assert.Null(connectionScope.Current);

        var sent = Assert.Single(outbound.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal(ExpectedTarget(provider, baseUrl, ModelFor(provider)), sent.Url);
        Assert.DoesNotContain(PoisonConfigurationCredential, sent.Url, StringComparison.Ordinal);
        Assert.DoesNotContain(PoisonConfigurationCredential, sent.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(SettingsCredential, sent.Url, StringComparison.Ordinal);
        Assert.DoesNotContain(SettingsCredential, sent.Body, StringComparison.Ordinal);
        AssertCredentialPlacement(provider, credential, sent.Headers);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "settings_runtime_rejected", EgressFailureKind.Configuration)]
    [InlineData(HttpStatusCode.Unauthorized, "settings_runtime_access_denied", EgressFailureKind.Policy)]
    [InlineData(HttpStatusCode.Forbidden, "settings_runtime_access_denied", EgressFailureKind.Policy)]
    [InlineData(HttpStatusCode.NotFound, "runtime_configuration_missing", EgressFailureKind.Configuration)]
    [InlineData(HttpStatusCode.RequestTimeout, "settings_runtime_unavailable", EgressFailureKind.Availability)]
    [InlineData(HttpStatusCode.TooManyRequests, "settings_runtime_unavailable", EgressFailureKind.Availability)]
    [InlineData(HttpStatusCode.InternalServerError, "settings_runtime_unavailable", EgressFailureKind.Availability)]
    public async Task SettingsRuntimeClient_MapsStatusWithoutReflectingUpstreamDetails(
        HttpStatusCode statusCode,
        string expectedCode,
        EgressFailureKind expectedKind)
    {
        const string sensitiveDetail = "https://quarantined.internal/path?credential=must-not-leak";
        var configuration = SettingsEndpointConfiguration();
        using var client = new HttpClient(new RecordingHandler(_ => Task.FromResult(
            new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(sensitiveDetail)
            })));
        var settings = new SettingsRuntimeClient(configuration, new StaticHttpClientFactory(client));

        var exception = await Assert.ThrowsAsync<EgressOperationException>(() =>
            settings.GetProviderConnectionAsync(LlmProviderKind.OpenAI, CancellationToken.None));

        Assert.Equal(expectedCode, exception.Failure.Code);
        Assert.Equal(expectedKind, exception.Failure.Kind);
        Assert.Equal((int)statusCode, exception.Failure.StatusCode);
        Assert.DoesNotContain(sensitiveDetail, JsonSerializer.Serialize(exception.Failure), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "settings_runtime_unavailable")]
    [InlineData(true, "settings_runtime_timeout")]
    public async Task SettingsRuntimeClient_MapsDependencyFailuresToAvailability(
        bool timeout,
        string expectedCode)
    {
        const string sensitiveDetail = "settings.internal/path?token=must-not-leak";
        using var client = new HttpClient(new RecordingHandler(_ =>
            Task.FromException<HttpResponseMessage>(timeout
                ? new TaskCanceledException(sensitiveDetail)
                : new HttpRequestException(sensitiveDetail))));
        var settings = new SettingsRuntimeClient(
            SettingsEndpointConfiguration(),
            new StaticHttpClientFactory(client));

        var exception = await Assert.ThrowsAsync<EgressOperationException>(() =>
            settings.GetProviderConnectionAsync(LlmProviderKind.OpenAI, CancellationToken.None));

        Assert.Equal(expectedCode, exception.Failure.Code);
        Assert.Equal(EgressFailureKind.Availability, exception.Failure.Kind);
        Assert.DoesNotContain(sensitiveDetail, JsonSerializer.Serialize(exception.Failure), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteAsync_QuarantinedConnection_IsConfigurationFailureBeforeProviderInvocation()
    {
        const string sensitiveDetail = "https://quarantined.internal/path?credential=must-not-leak";
        var configuration = SettingsEndpointConfiguration();
        using var client = new HttpClient(new RecordingHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(sensitiveDetail)
            })));
        var settings = new SettingsRuntimeClient(configuration, new StaticHttpClientFactory(client));
        var provider = new CountingProviderClient(LlmProviderKind.OpenAI);
        var completion = new ProviderCompletionService(
            settings,
            new ProviderConnectionScope(),
            [provider],
            configuration);
        var request = new EgressProviderCompletionRequest(new LlmTurnRequest(
            AgentId: "quarantined-origin-agent",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-test",
            SystemPrompt: "private system prompt",
            Messages: [new LlmMessage(LlmMessageRole.User, "private user prompt")],
            Tools: [],
            MaxToolIterations: 1));

        var response = await completion.CompleteAsync(request, CancellationToken.None);

        Assert.Null(response.Result);
        Assert.Equal("settings_runtime_rejected", response.Failure?.Code);
        Assert.Equal(EgressFailureKind.Configuration, response.Failure?.Kind);
        Assert.Equal((int)HttpStatusCode.BadRequest, response.Failure?.StatusCode);
        Assert.Equal(0, provider.CallCount);
        Assert.DoesNotContain(sensitiveDetail, JsonSerializer.Serialize(response), StringComparison.Ordinal);
    }

    private static IReadOnlyList<ILlmProviderClient> CreateRealAdapters(
        IProviderOutboundClientFactory outbound,
        IConfiguration configuration,
        ProviderConnectionScope connectionScope) =>
    [
        new OpenAiProviderClient(
            outbound,
            configuration,
            NullLogger<OpenAiProviderClient>.Instance,
            connectionScope,
            P2PolicyTestValues.EgressPolicy()),
        new ClaudeProviderClient(
            outbound,
            NullLogger<ClaudeProviderClient>.Instance,
            configuration,
            connectionScope,
            P2PolicyTestValues.EgressPolicy()),
        new GeminiProviderClient(
            outbound,
            NullLogger<GeminiProviderClient>.Instance,
            configuration,
            connectionScope,
            P2PolicyTestValues.EgressPolicy()),
        new LMStudioProviderClient(
            outbound,
            configuration,
            NullLogger<LMStudioProviderClient>.Instance,
            connectionScope,
            P2PolicyTestValues.EgressPolicy()),
        new OllamaProviderClient(
            outbound,
            configuration,
            NullLogger<OllamaProviderClient>.Instance,
            connectionScope,
            P2PolicyTestValues.EgressPolicy()),
        new OpenRouterProviderClient(
            outbound,
            configuration,
            NullLogger<OpenRouterProviderClient>.Instance,
            connectionScope,
            P2PolicyTestValues.EgressPolicy())
    ];

    private static IConfiguration SettingsEndpointConfiguration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:SettingsBaseUrl"] = "https://settings.internal"
        }).Build();

    private static void AssertCredentialPlacement(
        LlmProviderKind provider,
        string? credential,
        IReadOnlyDictionary<string, string[]> headers)
    {
        Assert.DoesNotContain(
            headers.SelectMany(header => header.Value),
            value => value.Contains(PoisonConfigurationCredential, StringComparison.Ordinal));

        var expectedHeader = provider switch
        {
            LlmProviderKind.OpenAI or LlmProviderKind.OpenRouter => "Authorization",
            LlmProviderKind.Claude => "x-api-key",
            LlmProviderKind.Gemini => "x-goog-api-key",
            LlmProviderKind.LMStudio => null,
            LlmProviderKind.Ollama => null,
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };

        if (expectedHeader is null)
        {
            Assert.Null(credential);
            Assert.DoesNotContain("Authorization", headers.Keys, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("x-api-key", headers.Keys, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("x-goog-api-key", headers.Keys, StringComparer.OrdinalIgnoreCase);
            return;
        }

        var expectedCredential = Assert.IsType<string>(credential);
        Assert.Equal(SettingsCredential, expectedCredential);
        var credentialHeaders = headers
            .Where(header => header.Value.Any(value => value.Contains(expectedCredential, StringComparison.Ordinal)))
            .Select(header => header.Key)
            .ToArray();
        Assert.Single(credentialHeaders);
        Assert.Equal(expectedHeader, credentialHeaders[0], ignoreCase: true);
        var actualValues = headers.Single(header =>
            string.Equals(header.Key, expectedHeader, StringComparison.OrdinalIgnoreCase)).Value;
        Assert.Equal(
            provider is LlmProviderKind.OpenAI or LlmProviderKind.OpenRouter
                ? [$"Bearer {expectedCredential}"]
                : [expectedCredential],
            actualValues);
    }

    private static string ModelFor(LlmProviderKind provider) => provider switch
    {
        LlmProviderKind.OpenAI => "gpt-completion-test",
        LlmProviderKind.Claude => "claude-completion-test",
        LlmProviderKind.Gemini => "gemini-completion-test",
        LlmProviderKind.LMStudio => "lmstudio-completion-test",
        LlmProviderKind.Ollama => "ollama-completion-test",
        LlmProviderKind.OpenRouter => "openrouter/completion-test",
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    private static string ExpectedTarget(
        LlmProviderKind provider,
        string baseUrl,
        string model) => provider switch
    {
        LlmProviderKind.Gemini => $"{baseUrl.TrimEnd('/')}/models/{model}:generateContent",
        LlmProviderKind.LMStudio => $"{baseUrl.TrimEnd('/')}/chat/completions",
        LlmProviderKind.Ollama => $"{baseUrl.TrimEnd('/')}/api/chat",
        _ => baseUrl
    };

    private static HttpResponseMessage SuccessResponse(LlmProviderKind provider)
    {
        var body = provider switch
        {
            LlmProviderKind.OpenAI =>
                $"{{\"model\":\"{ModelFor(provider)}\",\"choices\":[{{\"message\":{{\"content\":\"completion-ok\"}}}}],\"usage\":{{\"prompt_tokens\":7,\"completion_tokens\":2}}}}",
            LlmProviderKind.Claude =>
                $"{{\"model\":\"{ModelFor(provider)}\",\"content\":[{{\"type\":\"text\",\"text\":\"completion-ok\"}}],\"usage\":{{\"input_tokens\":7,\"output_tokens\":2}}}}",
            LlmProviderKind.Gemini =>
                """{"candidates":[{"content":{"parts":[{"text":"completion-ok"}]}}],"usageMetadata":{"promptTokenCount":7,"candidatesTokenCount":2}}""",
            LlmProviderKind.LMStudio =>
                $"{{\"model\":\"{ModelFor(provider)}\",\"choices\":[{{\"message\":{{\"content\":\"completion-ok\"}}}}],\"usage\":{{\"prompt_tokens\":7,\"completion_tokens\":2}}}}",
            LlmProviderKind.Ollama =>
                $"{{\"model\":\"{ModelFor(provider)}\",\"message\":{{\"role\":\"assistant\",\"content\":\"completion-ok\"}},\"prompt_eval_count\":7,\"eval_count\":2}}",
            LlmProviderKind.OpenRouter =>
                $"{{\"model\":\"{ModelFor(provider)}\",\"choices\":[{{\"message\":{{\"content\":\"completion-ok\"}}}}],\"usage\":{{\"prompt_tokens\":7,\"completion_tokens\":2}}}}",
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private sealed class AtomicSettingsConnectionStub(ProviderRuntimeConnectionRecord connection)
        : ISettingsRuntimeClient
    {
        public int ProviderConnectionReads { get; private set; }
        public LlmProviderKind? RequestedProvider { get; private set; }

        public Task<ProviderRuntimeConnectionRecord> GetProviderConnectionAsync(
            LlmProviderKind provider,
            CancellationToken cancellationToken)
        {
            ProviderConnectionReads++;
            RequestedProvider = provider;
            return Task.FromResult(connection);
        }

        public Task<WebSearchRuntimeConnectionRecord> GetSearchConnectionAsync(
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Provider completion must not read search configuration.");
    }

    private sealed class RecordingProviderOutboundFactory(
        LlmProviderKind responseProvider,
        HttpResponseMessage response) : IProviderOutboundClientFactory
    {
        public int ClientCreations { get; private set; }
        public LlmProviderKind? CreatedForProvider { get; private set; }
        public string? CreatedForTarget { get; private set; }
        public List<RecordedRequest> Requests { get; } = [];

        public HttpClient CreateClient(LlmProviderKind provider, string targetUrl)
        {
            ClientCreations++;
            CreatedForProvider = provider;
            CreatedForTarget = targetUrl;
            return new HttpClient(new RecordingHandler(async request =>
            {
                var body = request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync();
                var headers = request.Headers
                    .ToDictionary(
                        header => header.Key,
                        header => header.Value.ToArray(),
                        StringComparer.OrdinalIgnoreCase);
                Requests.Add(new RecordedRequest(
                    request.Method,
                    request.RequestUri?.ToString() ?? string.Empty,
                    headers,
                    body));

                Assert.Equal(responseProvider, provider);
                return response;
            }));
        }
    }

    private sealed class CountingProviderClient(LlmProviderKind provider) : ILlmProviderClient
    {
        public LlmProviderKind Provider { get; } = provider;
        public int CallCount { get; private set; }

        public Task<LlmTurnResult> CompleteTurnAsync(
            LlmTurnRequest request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException("The provider must not be invoked for rejected runtime settings.");
        }
    }

    private sealed class StaticHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name = "") => client;
    }

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request);
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Url,
        IReadOnlyDictionary<string, string[]> Headers,
        string Body);
}
