using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ConnectAdminApiTests
{
    private const string JwtIssuer = "openparrot.identity";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static string IssueJwt(string userId, UserRole role) =>
        TestJwt.IssueAccessToken(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
                ["OpenParrot:Identity:Jwt:Issuer"] = JwtIssuer,
            }).Build(),
            userId,
            $"{userId}@example.com",
            userId,
            role);

    [Fact]
    public async Task AdminListUsers_RequiresAdminScope()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { users = Array.Empty<object>() }));
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);
        var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("regular-user", UserRole.User));
        var userResponse = await client.GetAsync("/api/admin/users");
        Assert.Equal(HttpStatusCode.Forbidden, userResponse.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));
        var adminResponse = await client.GetAsync("/api/admin/users");
        Assert.Equal(HttpStatusCode.OK, adminResponse.StatusCode);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminUpdateUser_ProxiesToIdentity()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { updated = true }));
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));

        var response = await client.PatchAsync(
            "/api/admin/users/u-1",
            JsonContent.Create(new { displayName = "New" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = httpFactory.Requests.Single(r =>
            r.Host == "openparrot-identity"
            && r.Path == "/api/identity/users/u-1"
            && r.Method == HttpMethod.Patch);
        Assert.Contains("displayName", forwarded.Body, StringComparison.Ordinal);

        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("Provider origin 'http://192.168.178.212:1234' is not in the administrator allowlist.", "The provider origin is not in the administrator allowlist.")]
    [InlineData("Upstream exception includes credential sensitive-provider-value.", "The provider configuration is invalid. Check the origin and credential policy.")]
    [InlineData("sensitive-provider-value", "The provider configuration is invalid. Check the origin and credential policy.")]
    public async Task AdminSaveProvider_ReportsSettingsValidationError(string error, string expectedError)
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.BadRequest, new { error }));
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));

        var response = await client.PutAsJsonAsync(
            "/api/admin/settings/providers/LMStudio",
            new { enabledModels = Array.Empty<string>(), modelPricing = Array.Empty<object>(), baseUrl = "http://192.168.178.212:1234/v1" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expectedError, body.RootElement.GetProperty("error").GetString());
        Assert.Equal("provider_validation_failed", body.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain("192.168.178.212", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain("sensitive-provider-value", await response.Content.ReadAsStringAsync());
        Assert.Contains(httpFactory.Requests, request => request.Host == "openparrot-settings"
            && request.Path == "/api/settings/providers/LMStudio" && request.Method == HttpMethod.Put);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminReplaceUserAgentAssignments_PersistsAndReturns()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { ok = true }));
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));

        var response = await client.PutAsJsonAsync(
            "/api/admin/users/u-1/agents",
            new UserAgentAssignmentsUpsert(["jarvis", "hacka"]),
            JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var settingsCall = httpFactory.Requests.SingleOrDefault(r =>
            r.Path.StartsWith("/api/settings/users/u-1/agents", StringComparison.Ordinal)
            && r.Method == HttpMethod.Put);
        Assert.False(string.IsNullOrWhiteSpace(settingsCall.Path));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminStatisticsOverview_ProxiesToSession_WithRange()
    {
        var root = CreateAgentsRoot();
        var from = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2025, 1, 31, 0, 0, 0, TimeSpan.Zero);
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-session"
                && request.RequestUri.AbsolutePath == "/api/statistics/overview"
                && HttpMethod.Get == request.Method)
            {
                Assert.NotNull(request.RequestUri.Query);
                Assert.Contains("from=", request.RequestUri.Query, StringComparison.Ordinal);
                Assert.Contains("to=", request.RequestUri.Query, StringComparison.Ordinal);
                return JsonResponse(HttpStatusCode.OK, new StatisticsOverview(
                    From: from,
                    To: to,
                    UserCount: 0,
                    AgentCount: 0,
                    TaskTotal: 0,
                    TasksByStatus: new Dictionary<string, int>(),
                    JobCount: 0,
                    JobsEnabled: 0,
                    JobsDisabled: 0,
                    RunTotal: 0,
                    RunsByStatus: new Dictionary<string, int>(),
                    InputTokens: 0,
                    OutputTokens: 0,
                    EstimatedCost: 0m,
                    UsageRecordCount: 0));
            }
            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));

        var response = await client.GetAsync($"/api/admin/statistics/overview?from={Uri.EscapeDataString(from.UtcDateTime.ToString("o"))}&to={Uri.EscapeDataString(to.UtcDateTime.ToString("o"))}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminComputeOverview_RejectsUsers_AndProxiesForAdministrators()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.RequestUri?.AbsolutePath == "/api/monitoring/overview"
                ? JsonResponse(HttpStatusCode.OK, new ComputeOverview(null, true, 60, null, [], [], 0, 0))
                : JsonResponse(HttpStatusCode.NotFound, new { error = "unexpected" }));
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);
        var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("regular-user", UserRole.User));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/compute/overview")).StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Path == "/api/monitoring/overview");

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/compute/overview")).StatusCode);
        Assert.Single(httpFactory.Requests, request => request.Path == "/api/monitoring/overview" && request.Host == "openparrot-session");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminProviderBudgets_MergesSettingsCaps_AsAdminSource()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-session"
                && request.RequestUri.AbsolutePath == "/api/statistics/providers/budgets")
            {
                return JsonResponse(HttpStatusCode.OK, new[]
                {
                    new StatisticsProviderBudget(
                        Provider: "OpenAi",
                        MonthlyMoneyCap: 50m,
                        SpentMonthToDate: 10m,
                        RemainingAmount: 40m,
                        CapSource: ProviderBudgetSource.None,
                        MonthlyTokenCap: null,
                        UsedMonthToDateTokens: 0,
                        RemainingTokens: null,
                        TokenCapSource: ProviderBudgetSource.None,
                        BillingSource: ProviderBudgetSource.None,
                        ExternalAvailableAmount: null,
                        ExternalTotalGrantedAmount: null,
                        LiveFetchedAt: null,
                        LiveError: null,
                        InputTokens: 0,
                        OutputTokens: 0,
                        RecordCount: 0,
                        MonthStartUtc: new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero))
                });
            }
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/providers")
            {
                return JsonResponse(HttpStatusCode.OK, new[]
                {
                    new ProviderSettingsRecord(
                        Provider: LlmProviderKind.OpenAI,
                        HasApiKey: true,
                        ApiKeyPreview: "sk-***",
                        AvailableModels: ["gpt-4o"],
                        EnabledModels: ["gpt-4o"],
                        ModelPricing: [],
                        BaseUrl: null,
                        MonthlyMoneyCap: 100m,
                        MonthlyTokenCap: 1_000_000,
                        UpdatedAt: DateTimeOffset.UtcNow)
                });
            }
            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));

        var response = await client.GetAsync("/api/admin/statistics/providers/budgets");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var merged = await response.Content.ReadFromJsonAsync<List<StatisticsProviderBudget>>(JsonOptions);
        Assert.NotNull(merged);
        var openAi = merged!.Single(b => b.Provider == "OpenAi");
        Assert.Equal(100m, openAi.MonthlyMoneyCap);
        Assert.Equal(ProviderBudgetSource.Admin, openAi.CapSource);
        Assert.Equal(90m, openAi.RemainingAmount);
        Assert.Equal(1_000_000L, openAi.MonthlyTokenCap);
        Assert.Equal(ProviderBudgetSource.Admin, openAi.TokenCapSource);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task StreamsRunById_RequiresAgentsReadScope()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(_ =>
            JsonResponse(HttpStatusCode.OK, new { ok = true }));
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);
        var client = factory.CreateClient();

        var noScopeResponse = await client.GetAsync("/api/streams/runs/run-1");
        Assert.Equal(HttpStatusCode.Unauthorized, noScopeResponse.StatusCode);

        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("/api/streams/runs/run-1", HttpStatusCode.GatewayTimeout)]
    [InlineData("/api/streams/runs/by-correlation/correlation-1", HttpStatusCode.OK)]
    public async Task Streams_HangingUpstreamOpening_IsBounded(string path, HttpStatusCode expected)
    {
        var root = CreateAgentsRoot();
        try
        {
            var httpFactory = new AsyncHttpClientFactory(async (request, ct) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/stream", StringComparison.Ordinal))
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return JsonResponse(HttpStatusCode.OK, new { runId = "run-1", userId = "admin-user" });
            });
            await using var factory = new ConnectAdminApiFactory(root, httpFactory,
                new Dictionary<string, string?> { ["OpenParrot:InternalHttpTimeoutSeconds"] = "1" });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", IssueJwt("admin-user", UserRole.Admin));
            using var response = await client.GetAsync(path).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(expected, response.StatusCode);
            if (expected == HttpStatusCode.OK)
                Assert.Contains("event: run.failed", await response.Content.ReadAsStringAsync());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Streams_OpeningBudget_DoesNotLimitStreamBody()
    {
        var root = CreateAgentsRoot();
        try
        {
            var httpFactory = new AsyncHttpClientFactory((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new DelayedEventContent() }));
            await using var factory = new ConnectAdminApiFactory(root, httpFactory,
                new Dictionary<string, string?> { ["OpenParrot:InternalHttpTimeoutSeconds"] = "1" });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", IssueJwt("admin-user", UserRole.Admin));
            using var response = await client.GetAsync("/api/streams/runs/run-1").WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("run.completed", await response.Content.ReadAsStringAsync());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task AdminSettingsFacade_RequiresAdmin_AndConstructsPublicLocation()
    {
        var root = CreateAgentsRoot();
        var now = DateTimeOffset.UtcNow;
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.Method == HttpMethod.Post
            && request.RequestUri?.AbsolutePath == "/api/settings/channels/email/mail-main/rules"
                ? JsonResponse(HttpStatusCode.Created, new EmailRoutingRuleRecord(
                    "rule-1",
                    "mail-main",
                    100,
                    null,
                    null,
                    null,
                    "urgent",
                    "jarvis",
                    true,
                    now))
                : JsonResponse(HttpStatusCode.NotFound, new { error = "unexpected" }));
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);

        var userClient = factory.CreateClient();
        userClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("regular-user", UserRole.User));
        var request = new EmailRoutingRuleUpsert("jarvis", MatchSubjectContains: "urgent");
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await userClient.PostAsJsonAsync("/api/admin/settings/channels/email/mail-main/rules", request, JsonOptions)).StatusCode);
        Assert.Empty(httpFactory.Requests);

        var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));
        var response = await adminClient.PostAsJsonAsync("/api/admin/settings/channels/email/mail-main/rules", request, JsonOptions);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("/api/admin/settings/channels/email/mail-main/rules/rule-1", response.Headers.Location?.OriginalString);
        Assert.Contains(httpFactory.Requests, forwarded =>
            forwarded.ClientName == OpenParrotSecurity.InternalClientName
            && forwarded.Method == HttpMethod.Post
            && forwarded.Path == "/api/settings/channels/email/mail-main/rules");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminRouteFacade_RequiresAdmin_AndRewritesReplayLocation()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.Method == HttpMethod.Post
                && request.RequestUri?.AbsolutePath == "/api/route/dead-letters/42/replay")
            {
                return JsonResponse(HttpStatusCode.Accepted, new { replayed = true });
            }
            if (request.Method == HttpMethod.Delete
                && request.RequestUri?.AbsolutePath == "/api/route/dead-letters")
            {
                return JsonResponse(HttpStatusCode.OK, new { deletedCount = 2, agentId = "jarvis" });
            }
            return JsonResponse(HttpStatusCode.NotFound, new { error = "unexpected" });
        });
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);

        var userClient = factory.CreateClient();
        userClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("regular-user", UserRole.User));
        Assert.Equal(HttpStatusCode.Forbidden, (await userClient.PostAsync("/api/admin/route/dead-letters/42/replay", null)).StatusCode);
        Assert.Empty(httpFactory.Requests);

        var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));
        var response = await adminClient.PostAsync("/api/admin/route/dead-letters/42/replay", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("/api/admin/route/dead-letters", response.Headers.Location?.OriginalString);
        Assert.Contains(httpFactory.Requests, forwarded => forwarded.Path == "/api/route/dead-letters/42/replay");

        var deleteResponse = await adminClient.DeleteAsync("/api/admin/route/dead-letters?agentId=jarvis");
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        Assert.Equal(2, (await deleteResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deletedCount").GetInt32());
        Assert.Contains(httpFactory.Requests, forwarded =>
            forwarded.Method == HttpMethod.Delete
            && forwarded.Path == "/api/route/dead-letters"
            && forwarded.Query.Contains("agentId=jarvis", StringComparison.Ordinal));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ConnectDoesNotMapLegacySettingsOrRouteAliases()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { ok = true }));
        await using var factory = new ConnectAdminApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/settings/monitoring")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/route/dead-letters")).StatusCode);
        Assert.Empty(httpFactory.Requests);

        Directory.Delete(root, recursive: true);
    }

    private static string CreateAgentsRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-connect-admin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object body) =>
        new(status)
        {
            Content = JsonContent.Create(body, options: new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new JsonStringEnumConverter() }
            })
        };

    private sealed class ConnectAdminApiFactory(
        string agentsRoot,
        IHttpClientFactory httpClientFactory,
        IReadOnlyDictionary<string, string?>? extraSettings = null) : WebApplicationFactory<OpenParrot.Connect.ConnectEntryPoint>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:RouteBaseUrl", "http://openparrot-route");
            builder.UseSetting("OpenParrot:SessionBaseUrl", "http://openparrot-session");
            builder.UseSetting("OpenParrot:SettingsBaseUrl", "http://openparrot-settings");
            builder.UseSetting("OpenParrot:Attachments:RootPath", Path.Combine(agentsRoot, "_attachments"));
            builder.UseSetting("OpenParrot:Security:ClientApiKey", "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            builder.UseSetting("OpenParrot:Security:ClientApiKeyEnabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientUserId", "integration-user");
            builder.UseSetting("OpenParrot:Security:ClientAllowedAgentIds", "jarvis,agent-1,shared-helper,alice-agent,bob-agent");
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", JwtIssuer);
            builder.UseSetting("OpenParrot:IdentityBaseUrl", "http://openparrot-identity");
            if (extraSettings is not null)
            {
                foreach (var entry in extraSettings)
                {
                    builder.UseSetting(entry.Key, entry.Value);
                }
            }
            builder.UseSetting("OpenParrot:Security:ClientScopes", string.Join(',',
                OpenParrotSecurity.ScopeMessagesWrite,
                OpenParrotSecurity.ScopeTelegramInbound,
                OpenParrotSecurity.ScopeQuestionsWrite,
                OpenParrotCapabilities.RunsRead));
            builder.UseSetting("OpenParrot:Security:InternalScopes", string.Join(',',
                OpenParrotSecurity.ScopeRouteWrite,
                OpenParrotSecurity.ScopeRouteRead,
                OpenParrotSecurity.ScopeSessionsWrite,
                OpenParrotSecurity.ScopeSessionsRead,
                OpenParrotSecurity.ScopeAuditWrite,
                OpenParrotSecurity.ScopeTelegramOutbound,
                OpenParrotSecurity.ScopeAgentsRead,
                OpenParrotSecurity.ScopeAgentsWrite,
                OpenParrotSecurity.ScopeSettingsRead,
                OpenParrotSecurity.ScopeSettingsWrite));
            builder.ConfigureTestServices(services =>
            {
                TestAccessTokenLiveState.Add(services);
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton(httpClientFactory);
                services.AddHostedService(static sp => sp.GetRequiredService<TelegramDeliveryService>());
                services.AddHostedService(static sp => sp.GetRequiredService<EmailDeliveryService>());
            });
        }
    }

    private sealed class RecordingHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : IHttpClientFactory
    {
        public ConcurrentQueue<(string ClientName, string Path, string Query, string Host, HttpMethod Method, string? Body)> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(new RecordingHandler(this, responseFactory, name), disposeHandler: true);

        private sealed class RecordingHandler(RecordingHttpClientFactory owner, Func<HttpRequestMessage, HttpResponseMessage> responseFactory, string clientName) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
                owner.Requests.Enqueue((clientName, request.RequestUri?.AbsolutePath ?? string.Empty, request.RequestUri?.Query ?? string.Empty, request.RequestUri?.Host ?? string.Empty, request.Method, body));

                if (request.RequestUri?.AbsolutePath is { } path
                    && path.StartsWith("/api/settings/users/", StringComparison.Ordinal)
                    && path.EndsWith("/agents", StringComparison.Ordinal))
                {
                    var userId = Uri.UnescapeDataString(path["/api/settings/users/".Length..^"/agents".Length]);
                    return JsonResponse(HttpStatusCode.OK, new UserAgentAssignmentsRecord(userId, ["jarvis", "hacka"], DateTimeOffset.UtcNow));
                }

                if (request.RequestUri?.AbsolutePath == "/api/settings/agents" && string.IsNullOrEmpty(request.RequestUri.Query))
                {
                    return JsonResponse(HttpStatusCode.OK, Array.Empty<AgentConfigurationSummary>());
                }

                return responseFactory(request);
            }
        }
    }

    private sealed class AsyncHttpClientFactory(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new AsyncHandler(responder));
        private sealed class AsyncHandler(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                => responder(request, ct);
        }
    }

    private sealed class DelayedEventContent : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await Task.Delay(1500);
            await stream.WriteAsync("event: run.completed\ndata: {}\n\n"u8.ToArray());
        }
    }

    private sealed class ThrowingHttpClientFactory(HttpRequestException exception) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ThrowingHandler(exception), disposeHandler: true);

        private sealed class ThrowingHandler(HttpRequestException exception) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromException<HttpResponseMessage>(exception);
        }
    }
}
