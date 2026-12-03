using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class EgressSecurityTests
{
    [Fact]
    public async Task OutboundClient_ConnectsToTheVettedResolvedAddress()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var resolver = new RecordingResolver([IPAddress.Loopback]);
        var factory = new OutboundHttpClientFactory(resolver, EmptyConfiguration(), P2PolicyTestValues.EgressPolicy());
        var server = ServeOnceAsync(listener, "pinned-response", CancellationToken.None);

        using var client = factory.Create(
            new Uri($"http://provider.example:{port}/models"),
            allowSpecialAddresses: true,
            TimeSpan.FromSeconds(5));
        var body = await client.GetStringAsync($"http://provider.example:{port}/models");
        var requestHead = await server;

        Assert.Equal("pinned-response", body);
        Assert.Equal(1, resolver.CallCount);
        Assert.Equal("provider.example", resolver.LastHost);
        Assert.Contains($"Host: provider.example:{port}", requestHead, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OutboundClient_RejectsTheEntireMixedDnsAnswerSet()
    {
        var resolver = new RecordingResolver([IPAddress.Parse("1.1.1.1"), IPAddress.Loopback]);
        var factory = new OutboundHttpClientFactory(resolver, EmptyConfiguration(), P2PolicyTestValues.EgressPolicy());
        using var client = factory.Create(
            new Uri("http://mixed.example/"),
            allowSpecialAddresses: false,
            TimeSpan.FromSeconds(2));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("http://mixed.example/"));

        Assert.True(ContainsException<ProviderOriginPolicyException>(error));
        Assert.Equal(1, resolver.CallCount);
    }

    [Fact]
    public async Task OutboundClient_RejectsDeclaredBodiesOverTheConfiguredLimit()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var resolver = new RecordingResolver([IPAddress.Loopback]);
        var factory = new OutboundHttpClientFactory(resolver, EmptyConfiguration(), P2PolicyTestValues.EgressPolicy());
        var server = ServeOnceAsync(listener, new string('x', 64), CancellationToken.None);
        using var client = factory.Create(
            new Uri($"http://provider.example:{port}/models"),
            allowSpecialAddresses: true,
            TimeSpan.FromSeconds(5),
            successfulBodyLimitBytes: 16);

        var exception = await Assert.ThrowsAsync<UpstreamResponseLimitException>(() =>
            client.GetAsync($"http://provider.example:{port}/models"));
        await server;

        Assert.Equal(HttpStatusCode.OK, exception.StatusCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, LlmProviderFailureKind.Response, false)]
    [InlineData(HttpStatusCode.BadRequest, LlmProviderFailureKind.Request, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, LlmProviderFailureKind.Availability, true)]
    public async Task OutboundClient_OversizedResponses_PreserveFailoverClassification(
        HttpStatusCode statusCode,
        LlmProviderFailureKind expectedKind,
        bool expectedAvailability)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var resolver = new RecordingResolver([IPAddress.Loopback]);
        var factory = new OutboundHttpClientFactory(resolver, EmptyConfiguration(), P2PolicyTestValues.EgressPolicy());
        var bodyLimit = (int)statusCode is >= 200 and < 300
            ? 16
            : P2PolicyTestValues.EgressPolicy().ErrorBodyBytes;
        var server = ServeOnceAsync(
            listener,
            new string('x', bodyLimit + 1),
            statusCode,
            CancellationToken.None);
        using var client = factory.Create(
            new Uri($"http://provider.example:{port}/models"),
            allowSpecialAddresses: true,
            TimeSpan.FromSeconds(5),
            successfulBodyLimitBytes: 16);

        var exception = await Assert.ThrowsAsync<UpstreamResponseLimitException>(() =>
            client.GetAsync($"http://provider.example:{port}/models"));
        await server;
        var providerFailure = LlmProviderFailures.Transport(
            LlmProviderKind.OpenAI,
            "test-model",
            exception);

        Assert.Equal(statusCode, exception.StatusCode);
        Assert.Equal(statusCode, providerFailure.StatusCode);
        Assert.Equal(expectedKind, providerFailure.FailureKind);
        Assert.Equal(expectedAvailability, providerFailure.IsAvailabilityFailure);
    }

    [Fact]
    public async Task OutboundClient_RejectsOversizedStreamedBodiesWithoutDeclaredLength()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var resolver = new RecordingResolver([IPAddress.Loopback]);
        var factory = new OutboundHttpClientFactory(resolver, EmptyConfiguration(), P2PolicyTestValues.EgressPolicy());
        var server = ServeChunkedOnceAsync(listener, new string('x', 64), CancellationToken.None);
        using var client = factory.Create(
            new Uri($"http://provider.example:{port}/models"),
            allowSpecialAddresses: true,
            TimeSpan.FromSeconds(5),
            successfulBodyLimitBytes: 16);

        var exception = await Assert.ThrowsAsync<UpstreamResponseLimitException>(() =>
            client.GetAsync($"http://provider.example:{port}/models"));
        await server;

        Assert.Equal(HttpStatusCode.OK, exception.StatusCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "provider_discovery_response_too_large", EgressFailureKind.Response)]
    [InlineData(HttpStatusCode.BadRequest, "provider_discovery_rejected", EgressFailureKind.Response)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "provider_discovery_unavailable", EgressFailureKind.Availability)]
    public async Task ProviderDiscovery_PreservesStatusClassification_ForOversizedResponses(
        HttpStatusCode statusCode,
        string expectedCode,
        EgressFailureKind expectedKind)
    {
        var outbound = ResponseLimitFactory(statusCode);
        var service = new ProviderDiscoveryService(outbound, EmptyConfiguration(), P2PolicyTestValues.EgressPolicy());

        var exception = await Assert.ThrowsAsync<EgressOperationException>(() => service.DiscoverAsync(
            new EgressProviderDiscoveryRequest(LlmProviderKind.OpenAI, "test-key", null),
            CancellationToken.None));

        Assert.Equal(expectedCode, exception.Failure.Code);
        Assert.Equal(expectedKind, exception.Failure.Kind);
        Assert.Equal((int)statusCode, exception.Failure.StatusCode);
        Assert.DoesNotContain("api.openai.com", exception.Failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(
        LlmProviderKind.LMStudio,
        "https://lmstudio.example/v1/chat/completions",
        "https://lmstudio.example/v1/models",
        "{\"data\":[{\"id\":\"local-model\"}]}")]
    [InlineData(
        LlmProviderKind.LMStudio,
        "https://lmstudio.example/v1",
        "https://lmstudio.example/v1/models",
        "{\"data\":[{\"id\":\"local-model\"}]}")]
    [InlineData(
        LlmProviderKind.Ollama,
        "https://ollama.example/api/chat",
        "https://ollama.example/api/tags",
        "{\"models\":[{\"name\":\"local-model\"}]}")]
    [InlineData(
        LlmProviderKind.Ollama,
        "https://ollama.example/api",
        "https://ollama.example/api/tags",
        "{\"models\":[{\"name\":\"local-model\"}]}")]
    public async Task ProviderDiscovery_NormalizesOptionalCredentialProviderEndpointsAndBearerAuth(
        LlmProviderKind provider,
        string baseUrl,
        string expectedTarget,
        string responseBody)
    {
        string? authorization = null;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                [ProviderOriginPolicy.AllowedOriginsConfigurationKey] = ProviderOriginPolicy.GetCanonicalOrigin(baseUrl)
            }).Build();
        var outbound = new ScriptedOutboundFactory(target => new HttpClient(new DelegateHandler(request =>
        {
            authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            });
        })));
        var discovery = new ProviderDiscoveryService(outbound, configuration, P2PolicyTestValues.EgressPolicy());

        var models = await discovery.DiscoverAsync(
            new EgressProviderDiscoveryRequest(provider, "provider-key", baseUrl),
            CancellationToken.None);

        Assert.Equal(expectedTarget, Assert.Single(outbound.Targets).ToString());
        Assert.Equal("Bearer provider-key", authorization);
        Assert.Equal("local-model", Assert.Single(models).Name);
    }

    [Fact]
    public async Task LMStudioDiscovery_CallsLocalCatalogWithoutCredential()
    {
        string? authorization = null;
        var outbound = new ScriptedOutboundFactory(target => new HttpClient(new DelegateHandler(request =>
        {
            authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"data\":[{\"id\":\"keyless-model\"}]}",
                    Encoding.UTF8,
                    "application/json")
            });
        })));
        var discovery = new ProviderDiscoveryService(outbound, EmptyConfiguration(), P2PolicyTestValues.EgressPolicy());

        var models = await discovery.DiscoverAsync(
            new EgressProviderDiscoveryRequest(LlmProviderKind.LMStudio, null, null),
            CancellationToken.None);

        Assert.Equal("http://localhost:1234/v1/models", Assert.Single(outbound.Targets).ToString());
        Assert.Null(authorization);
        Assert.Equal("keyless-model", Assert.Single(models).Name);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "web_search_response_too_large", EgressFailureKind.Response)]
    [InlineData(HttpStatusCode.BadRequest, "web_search_rejected", EgressFailureKind.Response)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "web_search_unavailable", EgressFailureKind.Availability)]
    public async Task WebSearch_PreservesStatusClassification_ForOversizedResponses(
        HttpStatusCode statusCode,
        string expectedCode,
        EgressFailureKind expectedKind)
    {
        var settings = new StaticSettingsRuntimeClient(
            new ProviderRuntimeConnectionRecord(
                LlmProviderKind.Gemini,
                ProviderOriginPolicy.GetBuiltInDefaultBaseUrl(LlmProviderKind.Gemini),
                ProviderOriginPolicy.GetCanonicalOrigin(
                    ProviderOriginPolicy.GetBuiltInDefaultBaseUrl(LlmProviderKind.Gemini)),
                null,
                ProviderCredentialState.Missing,
                DateTimeOffset.UtcNow),
            new WebSearchRuntimeConnectionRecord(
                WebSearchProviderKind.Tavily,
                "test-key",
                null,
                "basic",
                5,
                true,
                DateTimeOffset.UtcNow));
        var service = new WebSearchService(
            settings,
            ResponseLimitFactory(statusCode),
            EmptyConfiguration(),
            P2PolicyTestValues.EgressPolicy());

        var response = await service.SearchAsync(
            new EgressWebSearchRequest("bounded response", null, null, null),
            CancellationToken.None);

        Assert.Equal(expectedCode, response.Failure?.Code);
        Assert.Equal(expectedKind, response.Failure?.Kind);
        Assert.Equal((int)statusCode, response.Failure?.StatusCode);
        Assert.DoesNotContain("api.tavily.com", response.Failure?.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "web_fetch_response_too_large", EgressFailureKind.Response)]
    [InlineData(HttpStatusCode.BadRequest, "web_fetch_rejected", EgressFailureKind.Response)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "web_fetch_unavailable", EgressFailureKind.Availability)]
    public async Task WebFetch_PreservesStatusClassification_ForOversizedResponses(
        HttpStatusCode statusCode,
        string expectedCode,
        EgressFailureKind expectedKind)
    {
        var service = new WebFetchService(ResponseLimitFactory(statusCode), P2PolicyTestValues.EgressPolicy());

        var response = await service.FetchAsync(
            new EgressWebFetchRequest("https://public.example/content", 1024),
            CancellationToken.None);

        Assert.Equal(expectedCode, response.Failure?.Code);
        Assert.Equal(expectedKind, response.Failure?.Kind);
        Assert.Equal((int)statusCode, response.Failure?.StatusCode);
        Assert.Equal((int)statusCode, response.StatusCode);
        Assert.DoesNotContain("public.example", response.Failure?.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProviderDiscovery_ReturnsTypedFailure_WhenProviderCaBundleIsInvalid()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["OpenParrot:Egress:ProviderCaBundlePath"] = "/definitely-missing/provider-ca.pem"
            }).Build();
        var outbound = new OutboundHttpClientFactory(
            new RecordingResolver([IPAddress.Parse("1.1.1.1")]),
            configuration,
            P2PolicyTestValues.EgressPolicy());
        var discovery = new ProviderDiscoveryService(outbound, configuration, P2PolicyTestValues.EgressPolicy());

        var exception = await Assert.ThrowsAsync<EgressOperationException>(() => discovery.DiscoverAsync(
            new EgressProviderDiscoveryRequest(
                LlmProviderKind.OpenAI,
                "credential-that-must-not-be-sent",
                null),
            CancellationToken.None));

        Assert.Equal("provider_ca_bundle_invalid", exception.Failure.Code);
        Assert.Equal(EgressFailureKind.Configuration, exception.Failure.Kind);
        Assert.DoesNotContain("/definitely-missing", exception.Failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebFetch_RevalidatesRedirectDestination_AndDeniesMetadata()
    {
        var outbound = new ScriptedOutboundFactory(uri =>
        {
            if (uri.Host == "public.example")
            {
                return new HttpClient(new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("https://169.254.169.254/latest/meta-data") }
                })));
            }
            throw new ProviderOriginPolicyException("metadata denied");
        });
        var service = new WebFetchService(outbound, P2PolicyTestValues.EgressPolicy());

        var response = await service.FetchAsync(
            new EgressWebFetchRequest("https://public.example/start", 1024),
            CancellationToken.None);

        Assert.Equal("web_fetch_destination_denied", response.Failure?.Code);
        Assert.Collection(
            outbound.Targets,
            uri => Assert.Equal("public.example", uri.Host),
            uri => Assert.Equal("169.254.169.254", uri.Host));
    }

    [Fact]
    public async Task WebFetch_PreservesPolicyClassification_WhenConnectCallbackExceptionIsWrapped()
    {
        const string sensitiveDetail = "private.example/path?credential=secret";
        var outbound = new ScriptedOutboundFactory(_ => new HttpClient(new DelegateHandler(_ =>
            throw new HttpRequestException(
                sensitiveDetail,
                new ProviderOriginPolicyException(sensitiveDetail)))));
        var service = new WebFetchService(outbound, P2PolicyTestValues.EgressPolicy());

        var response = await service.FetchAsync(
            new EgressWebFetchRequest("https://private.example/start", 1024),
            CancellationToken.None);

        Assert.Equal("web_fetch_destination_denied", response.Failure?.Code);
        Assert.Equal(EgressFailureKind.Policy, response.Failure?.Kind);
        Assert.DoesNotContain(sensitiveDetail, System.Text.Json.JsonSerializer.Serialize(response), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebFetch_TruncatesStreamAtTheCallerLimit()
    {
        var outbound = new ScriptedOutboundFactory(_ => new HttpClient(new DelegateHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new string('a', 128), Encoding.UTF8, "text/plain")
            }))));
        var service = new WebFetchService(outbound, P2PolicyTestValues.EgressPolicy());

        var response = await service.FetchAsync(
            new EgressWebFetchRequest("https://public.example/content", 16),
            CancellationToken.None);

        Assert.Null(response.Failure);
        Assert.True(response.Truncated);
        Assert.Equal(16, response.Content?.Length);
        Assert.Null(Assert.Single(outbound.SuccessfulBodyLimits));
    }

    [Fact]
    public async Task WebFetch_DoesNotSurfaceUpstreamErrorTextOrTargetDetails()
    {
        const string upstreamSecret = "upstream-secret-and-query";
        var outbound = new ScriptedOutboundFactory(_ => new HttpClient(new DelegateHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent(upstreamSecret)
            }))));
        var service = new WebFetchService(outbound, P2PolicyTestValues.EgressPolicy());

        var response = await service.FetchAsync(
            new EgressWebFetchRequest(
                $"https://public.example/private/path?token={upstreamSecret}",
                1024),
            CancellationToken.None);

        Assert.Equal("web_fetch_rejected", response.Failure?.Code);
        Assert.Equal(EgressFailureKind.Response, response.Failure?.Kind);
        Assert.Equal((int)HttpStatusCode.BadGateway, response.Failure?.StatusCode);
        Assert.Equal("https://public.example", response.Url);
        Assert.Null(response.Content);
        Assert.DoesNotContain(upstreamSecret, System.Text.Json.JsonSerializer.Serialize(response), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebFetch_RejectsHttpsRedirectDowngradeWithoutFollowingIt()
    {
        var outbound = new ScriptedOutboundFactory(_ => new HttpClient(new DelegateHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
            {
                Headers = { Location = new Uri("http://public.example/insecure") }
            }))));
        var service = new WebFetchService(outbound, P2PolicyTestValues.EgressPolicy());

        var response = await service.FetchAsync(
            new EgressWebFetchRequest("https://public.example/start", 1024),
            CancellationToken.None);

        Assert.Equal("web_fetch_redirect_downgrade", response.Failure?.Code);
        Assert.Single(outbound.Targets);
    }

    [Fact]
    public async Task WebFetch_StopsAfterFiveRedirects()
    {
        var outbound = new ScriptedOutboundFactory(target => new HttpClient(new DelegateHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.PermanentRedirect)
            {
                Headers = { Location = new Uri(target, "/next") }
            }))));
        var service = new WebFetchService(outbound, P2PolicyTestValues.EgressPolicy());

        var response = await service.FetchAsync(
            new EgressWebFetchRequest("https://public.example/start", 1024),
            CancellationToken.None);

        Assert.Equal("web_fetch_redirect_limit", response.Failure?.Code);
        Assert.Equal(6, outbound.Targets.Count);
    }

    [Fact]
    public async Task WebFetch_MapsInternalTimeoutToStableFailure()
    {
        var outbound = new ScriptedOutboundFactory(_ => new HttpClient(new DelegateHandler(_ =>
            throw new TaskCanceledException("sensitive timeout detail"))));
        var service = new WebFetchService(outbound, P2PolicyTestValues.EgressPolicy());

        var response = await service.FetchAsync(
            new EgressWebFetchRequest("https://public.example/start", 1024),
            CancellationToken.None);

        Assert.Equal("web_fetch_timeout", response.Failure?.Code);
        Assert.DoesNotContain("sensitive", response.Failure?.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://gemini-proxy.example")]
    [InlineData("https://generativelanguage.googleapis.com")]
    public async Task GoogleSearch_NeverSendsCustomOriginGeminiCredentialToGoogle(string credentialOrigin)
    {
        var customOrigin = "https://gemini-proxy.example";
        var settings = new StaticSettingsRuntimeClient(
            new ProviderRuntimeConnectionRecord(
                LlmProviderKind.Gemini,
                $"{customOrigin}/v1beta",
                credentialOrigin,
                "must-not-leak",
                ProviderCredentialState.Present,
                DateTimeOffset.UtcNow),
            new WebSearchRuntimeConnectionRecord(
                WebSearchProviderKind.Google,
                null,
                null,
                "basic",
                5,
                true,
                DateTimeOffset.UtcNow));
        var outbound = new ScriptedOutboundFactory(_ =>
            throw new InvalidOperationException("No request should be made."));
        var service = new WebSearchService(settings, outbound, EmptyConfiguration(), P2PolicyTestValues.EgressPolicy());

        var response = await service.SearchAsync(
            new EgressWebSearchRequest("security news", null, null, null),
            CancellationToken.None);

        Assert.Equal("web_search_credentials_missing", response.Failure?.Code);
        Assert.Empty(outbound.Targets);
    }

    private static IConfiguration EmptyConfiguration() =>
        new ConfigurationBuilder().AddInMemoryCollection().Build();

    private static ScriptedOutboundFactory ResponseLimitFactory(HttpStatusCode statusCode) =>
        new(_ => new HttpClient(new DelegateHandler(_ =>
            Task.FromException<HttpResponseMessage>(new UpstreamResponseLimitException(statusCode)))));

    private static bool ContainsException<T>(Exception exception) where T : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is T)
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<string> ServeOnceAsync(
        TcpListener listener,
        string body,
        CancellationToken cancellationToken)
        => await ServeOnceAsync(listener, body, HttpStatusCode.OK, cancellationToken);

    private static async Task<string> ServeOnceAsync(
        TcpListener listener,
        string body,
        HttpStatusCode statusCode,
        CancellationToken cancellationToken)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var stream = connection.GetStream();
        var buffer = new byte[8192];
        var read = await stream.ReadAsync(buffer, cancellationToken);
        var requestHead = Encoding.ASCII.GetString(buffer, 0, read);
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {(int)statusCode} {statusCode}\r\nContent-Length: {bodyBytes.Length}\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, cancellationToken);
        await stream.WriteAsync(bodyBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        listener.Stop();
        return requestHead;
    }

    private static async Task ServeChunkedOnceAsync(
        TcpListener listener,
        string body,
        CancellationToken cancellationToken)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var stream = connection.GetStream();
        var buffer = new byte[8192];
        var requestBytes = await stream.ReadAsync(buffer, cancellationToken);
        if (requestBytes == 0)
        {
            throw new EndOfStreamException("The test client closed before sending a request.");
        }
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var head = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n");
        var chunkHead = Encoding.ASCII.GetBytes($"{bodyBytes.Length:X}\r\n");
        await stream.WriteAsync(head, cancellationToken);
        await stream.WriteAsync(chunkHead, cancellationToken);
        await stream.WriteAsync(bodyBytes, cancellationToken);
        await stream.WriteAsync("\r\n0\r\n\r\n"u8.ToArray(), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        listener.Stop();
    }

    private sealed class RecordingResolver(IPAddress[] addresses) : IOutboundDnsResolver
    {
        public int CallCount { get; private set; }
        public string? LastHost { get; private set; }

        public ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            CallCount++;
            LastHost = host;
            return ValueTask.FromResult(addresses);
        }
    }

    private sealed class ScriptedOutboundFactory(Func<Uri, HttpClient> create) : IOutboundHttpClientFactory
    {
        public List<Uri> Targets { get; } = [];
        public List<int?> SuccessfulBodyLimits { get; } = [];

        public HttpClient Create(
            Uri target,
            bool allowSpecialAddresses,
            TimeSpan timeout,
            int? successfulBodyLimitBytes = null,
            bool useProviderCaBundle = false)
        {
            Targets.Add(target);
            SuccessfulBodyLimits.Add(successfulBodyLimitBytes);
            var client = create(target);
            client.Timeout = timeout;
            return client;
        }
    }

    private sealed class StaticSettingsRuntimeClient(
        ProviderRuntimeConnectionRecord provider,
        WebSearchRuntimeConnectionRecord search) : ISettingsRuntimeClient
    {
        public Task<ProviderRuntimeConnectionRecord> GetProviderConnectionAsync(
            LlmProviderKind requestedProvider,
            CancellationToken cancellationToken) =>
            Task.FromResult(provider);

        public Task<WebSearchRuntimeConnectionRecord> GetSearchConnectionAsync(CancellationToken cancellationToken) =>
            Task.FromResult(search);
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send(request);
    }
}
