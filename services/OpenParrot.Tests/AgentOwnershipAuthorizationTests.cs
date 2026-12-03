using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

/// <summary>
/// Covers Phase A2: per-agent OwnerUserId is persisted on upsert and Connect
/// enforces per-user scoping when authenticated as a non-admin JWT caller.
/// </summary>
public sealed class AgentOwnershipAuthorizationTests
{
    private const string JwtIssuer = "openparrot.identity";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static IConfiguration BuildJwtConfig()
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
            ["OpenParrot:Identity:Jwt:Issuer"] = JwtIssuer,
        }).Build();

    private static string IssueJwt(string userId, UserRole role)
        => TestJwt.IssueAccessToken(BuildJwtConfig(), userId, $"{userId}@example.com", userId, role);

    [Fact]
    public async Task Upsert_PersistsOwnerUserId_AndListFilter_ReturnsOwnedPlusShared()
    {
        var root = CreateAgentsRoot();
        try
        {
            var httpFactory = new NoopHttpClientFactory();
            await using var factory = new OwnershipConnectFactory(root, httpFactory);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin", UserRole.Admin));

            // Admin-key upserts: one shared agent (no owner) + two owned agents (alice, bob).
            await UpsertAgent(client, "shared-helper", ownerUserId: null);
            await UpsertAgent(client, "alice-agent", ownerUserId: "user-alice");
            await UpsertAgent(client, "bob-agent", ownerUserId: "user-bob");

            // Alice sees her agent + the shared one, but not Bob's.
            var aliceClient = factory.CreateClient();
            aliceClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
            var aliceList = await aliceClient.GetFromJsonAsync<List<AgentConfigurationSummary>>("/api/agents", JsonOptions);
            Assert.NotNull(aliceList);
            var aliceIds = aliceList!.Select(a => a.AgentId).OrderBy(x => x).ToArray();
            Assert.Equal(["alice-agent", "shared-helper"], aliceIds);

            // Admin sees everything.
            var adminClient = factory.CreateClient();
            adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin", UserRole.Admin));
            var adminList = await adminClient.GetFromJsonAsync<List<AgentConfigurationSummary>>("/api/agents", JsonOptions);
            Assert.NotNull(adminList);
            Assert.Equal(3, adminList!.Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UserCallingGetAgent_Returns404_WhenAgentOwnedByOtherUser()
    {
        var root = CreateAgentsRoot();
        try
        {
            await using var factory = new OwnershipConnectFactory(root, new NoopHttpClientFactory());
            var adminKeyed = factory.CreateClient();
            adminKeyed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin", UserRole.Admin));
            await UpsertAgent(adminKeyed, "bob-agent", ownerUserId: "user-bob");

            var aliceClient = factory.CreateClient();
            aliceClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
            var response = await aliceClient.GetAsync("/api/agents/bob-agent");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UserCreatingAgent_HasOwnerUserIdOverriddenToSelf()
    {
        var root = CreateAgentsRoot();
        try
        {
            await using var factory = new OwnershipConnectFactory(root, new NoopHttpClientFactory());
            var aliceClient = factory.CreateClient();
            aliceClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

            // Alice tries to create an agent claiming bob owns it \u2014 should be forced to alice.
            var forged = new AgentConfigurationUpsert(
                DisplayName: "alice-private",
                Description: "Alice's private assistant",
                Provider: LlmProviderKind.OpenAI,
                Model: "gpt-4o-mini")
            {
                OwnerUserId = "user-bob",
                OwnerUserIdSpecified = true
            };
            var resp = await aliceClient.PutAsJsonAsync("/api/agents/alice-private", forged, JsonOptions);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var stored = await resp.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
            Assert.NotNull(stored);
            Assert.Equal("user-alice", stored!.OwnerUserId);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UserMessagingOtherUsersAgent_Returns403()
    {
        var root = CreateAgentsRoot();
        try
        {
            var httpFactory = new NoopHttpClientFactory();
            await using var factory = new OwnershipConnectFactory(root, httpFactory);

            var adminKeyed = factory.CreateClient();
            adminKeyed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin", UserRole.Admin));
            await UpsertAgent(adminKeyed, "bob-agent", ownerUserId: "user-bob");

            var aliceClient = factory.CreateClient();
            aliceClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

            var response = await aliceClient.PostAsJsonAsync("/api/messages", new AgentRequest(
                AgentId: "bob-agent",
                UserId: "user-alice",
                Message: "hi",
                Channel: ChannelKind.Web,
                RequestedAt: DateTimeOffset.UtcNow), JsonOptions);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

            // Must not have forwarded to /api/route.
            Assert.DoesNotContain(httpFactory.SeenRequests, x => x.path == "/api/route");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BoundClientMessaging_OverridesForgedUserId_AndUsesAllowedAgentGrant()
    {
        var root = CreateAgentsRoot();
        try
        {
            var httpFactory = new NoopHttpClientFactory();
            await using var factory = new OwnershipConnectFactory(root, httpFactory);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            var admin = factory.CreateClient();
            admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin", UserRole.Admin));
            await UpsertAgent(admin, "jarvis", ownerUserId: "victim-user");

            var response = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
                AgentId: "jarvis",
                UserId: "victim-user",
                Message: "hi",
                Channel: ChannelKind.Web,
                RequestedAt: DateTimeOffset.UtcNow), JsonOptions);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.NotNull(httpFactory.LastRoutedRequest);
            Assert.Equal("integration-user", httpFactory.LastRoutedRequest!.UserId);
            Assert.Equal("jarvis", httpFactory.LastRoutedRequest.AgentId);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BoundClientMessaging_UnlistedAgentReturns403()
    {
        var root = CreateAgentsRoot();
        try
        {
            var httpFactory = new NoopHttpClientFactory();
            await using var factory = new OwnershipConnectFactory(root, httpFactory);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            var admin = factory.CreateClient();
            admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin", UserRole.Admin));
            await UpsertAgent(admin, "unlisted-agent", ownerUserId: null);

            var response = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
                AgentId: "unlisted-agent",
                UserId: "integration-user",
                Message: "hi",
                Channel: ChannelKind.Web,
                RequestedAt: DateTimeOffset.UtcNow), JsonOptions);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Null(httpFactory.LastRoutedRequest);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BoundClientSessionMessages_IsOutsideReviewedClientSurface()
    {
        var root = CreateAgentsRoot();
        try
        {
            var httpFactory = new NoopHttpClientFactory();
            await using var factory = new OwnershipConnectFactory(root, httpFactory);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            var admin = factory.CreateClient();
            admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin", UserRole.Admin));
            await UpsertAgent(admin, "jarvis", ownerUserId: null);

            var response = await client.GetAsync("/api/sessions/jarvis/messages?userId=victim-user");

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.DoesNotContain(httpFactory.SeenRequests, request => request.path.Contains("/api/sessions/", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UserDeletingSharedAgent_Returns403()
    {
        var root = CreateAgentsRoot();
        try
        {
            await using var factory = new OwnershipConnectFactory(root, new NoopHttpClientFactory());
            var adminKeyed = factory.CreateClient();
            adminKeyed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin", UserRole.Admin));
            await UpsertAgent(adminKeyed, "shared-helper", ownerUserId: null);

            var aliceClient = factory.CreateClient();
            aliceClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
            var resp = await aliceClient.DeleteAsync("/api/agents/shared-helper");
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ChatUsageUsesAuthenticatedUserAndDeniesUnassignedAgents()
    {
        var root = CreateAgentsRoot();
        try
        {
            var httpFactory = new NoopHttpClientFactory();
            await using var factory = new OwnershipConnectFactory(root, httpFactory);
            using var admin = factory.CreateClient();
            admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin", UserRole.Admin));
            await UpsertAgent(admin, "alice-agent", "user-alice");
            await UpsertAgent(admin, "bob-agent", "user-bob");
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
            using var response = await client.GetAsync("/api/agents/alice-agent/chat-sessions/chat-one/usage?userId=user-bob");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(123, (await response.Content.ReadFromJsonAsync<ChatSessionUsage>(JsonOptions))!.InputTokens);
            Assert.Equal("/api/agents/alice-agent/chat-sessions/chat-one/usage", httpFactory.LastRequestUri!.AbsolutePath);
            Assert.Equal("user-alice", System.Web.HttpUtility.ParseQueryString(httpFactory.LastRequestUri.Query)["userId"]);
            var forwardedCount = httpFactory.SeenRequests.Count(x => x.path.EndsWith("/usage", StringComparison.Ordinal));
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/agents/bob-agent/chat-sessions/chat-one/usage")).StatusCode);
            Assert.Equal(forwardedCount, httpFactory.SeenRequests.Count(x => x.path.EndsWith("/usage", StringComparison.Ordinal)));
            using var anonymous = factory.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/agents/alice-agent/chat-sessions/chat-one/usage")).StatusCode);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task UpsertAgent(HttpClient client, string agentId, string? ownerUserId)
    {
        var upsert = new AgentConfigurationUpsert(
            DisplayName: agentId,
            Description: $"Assistant for {agentId}",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini")
        {
            OwnerUserId = ownerUserId,
            OwnerUserIdSpecified = true
        };
        var response = await client.PutAsJsonAsync($"/api/agents/{agentId}", upsert, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static string CreateAgentsRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-ownership-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private sealed class NoopHttpClientFactory : IHttpClientFactory
    {
        private readonly Dictionary<string, AgentConfiguration> _agents = new(StringComparer.OrdinalIgnoreCase);

        public List<(string path, HttpMethod method)> SeenRequests { get; } = [];
        public AgentRequest? LastRoutedRequest { get; private set; }
        public Uri? LastRequestUri { get; private set; }

        public HttpClient CreateClient(string name)
            => new(new NoopHandler(this), disposeHandler: true);

        private sealed class NoopHandler(NoopHttpClientFactory owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.LastRequestUri = request.RequestUri;
                owner.SeenRequests.Add((request.RequestUri?.AbsolutePath ?? string.Empty, request.Method));

                if (request.RequestUri?.Host == "openparrot-settings")
                {
                    return await owner.HandleSettingsRequestAsync(request, cancellationToken);
                }

                if (request.RequestUri?.Host == "openparrot-session" && request.RequestUri.AbsolutePath.EndsWith("/usage", StringComparison.Ordinal))
                {
                    return JsonResponse(HttpStatusCode.OK, new ChatSessionUsage(123, 45, 0.001m, 1, 1, 0, 0, 0, 0, null, null, 90));
                }

                if (request.RequestUri?.AbsolutePath == "/api/route" && request.Method == HttpMethod.Post)
                {
                    owner.LastRoutedRequest = await request.Content!.ReadFromJsonAsync<AgentRequest>(JsonOptions, cancellationToken);
                    return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest(
                        "request-1",
                        owner.LastRoutedRequest!.AgentId,
                        owner.LastRoutedRequest.UserId,
                        DateTimeOffset.UtcNow));
                }

                if (request.RequestUri?.AbsolutePath == "/api/sessions/jarvis/messages"
                    && request.Method == HttpMethod.Get)
                {
                    return JsonResponse(HttpStatusCode.OK, new CursorPage<SessionMessage>([]));
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { ok = true }, options: JsonOptions)
                };
            }
        }

        private static HttpResponseMessage JsonResponse<T>(HttpStatusCode statusCode, T payload)
            => new(statusCode)
            {
                Content = JsonContent.Create(payload, options: JsonOptions)
            };

        private async Task<HttpResponseMessage> HandleSettingsRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri?.Query ?? string.Empty);

            if (path == "/api/settings/agents" && request.Method == HttpMethod.Get)
            {
                var forUserId = query["forUserId"];
                var visible = _agents.Values
                    .Where(agent => string.IsNullOrWhiteSpace(forUserId)
                        || string.IsNullOrWhiteSpace(agent.OwnerUserId)
                        || string.Equals(agent.OwnerUserId, forUserId, StringComparison.Ordinal))
                    .OrderBy(agent => agent.AgentId, StringComparer.OrdinalIgnoreCase)
                    .Select(agent => new AgentConfigurationSummary(
                        AgentId: agent.AgentId,
                        DisplayName: agent.DisplayName,
                        Description: agent.Description,
                        Provider: agent.Provider,
                        Model: agent.Model,
                        UpdatedAt: agent.UpdatedAt)
                    {
                        AvatarUpdatedAt = agent.AvatarUpdatedAt,
                        DelegationAllowlist = agent.DelegationAllowlist,
                        OwnerUserId = agent.OwnerUserId
                    })
                    .ToArray();
                return JsonResponse(HttpStatusCode.OK, visible);
            }

            if (path.StartsWith("/api/settings/agents/", StringComparison.Ordinal))
            {
                var agentId = Uri.UnescapeDataString(path["/api/settings/agents/".Length..]);

                if (request.Method == HttpMethod.Get)
                {
                    if (!_agents.TryGetValue(agentId, out var existing))
                    {
                        return JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
                    }

                    var forUserId = query["forUserId"];
                    if (!string.IsNullOrWhiteSpace(forUserId)
                        && !string.IsNullOrWhiteSpace(existing.OwnerUserId)
                        && !string.Equals(existing.OwnerUserId, forUserId, StringComparison.Ordinal))
                    {
                        return JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
                    }

                    return JsonResponse(HttpStatusCode.OK, existing);
                }

                if (request.Method == HttpMethod.Put)
                {
                    var upsert = await request.Content!.ReadFromJsonAsync<AgentConfigurationUpsert>(JsonOptions, cancellationToken)
                        ?? throw new InvalidOperationException("Missing agent upsert payload.");
                    var now = DateTimeOffset.UtcNow;
                    var updated = new AgentConfiguration(
                        AgentId: agentId,
                        DisplayName: upsert.DisplayName,
                        Description: upsert.Description,
                        Provider: upsert.Provider,
                        Model: upsert.Model,
                        UpdatedAt: now,
                        ToolAllowlist: upsert.ToolAllowlist,
                        MaxToolIterations: upsert.MaxToolIterations,
                        AllowedToolRiskLevels: upsert.AllowedToolRiskLevels)
                    {
                        SkillAllowlist = upsert.SkillAllowlist,
                        DelegationAllowlist = upsert.DelegationAllowlist,
                        OwnerUserId = upsert.OwnerUserId,
                        AvatarUpdatedAt = _agents.TryGetValue(agentId, out var existing) ? existing.AvatarUpdatedAt : null
                    };
                    _agents[agentId] = updated;
                    return JsonResponse(HttpStatusCode.OK, updated);
                }

                if (request.Method == HttpMethod.Delete)
                {
                    return _agents.Remove(agentId)
                        ? new HttpResponseMessage(HttpStatusCode.NoContent)
                        : JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
                }
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        }
    }

    private sealed class OwnershipConnectFactory(string agentsRoot, IHttpClientFactory httpClientFactory) : WebApplicationFactory<OpenParrot.Connect.ConnectEntryPoint>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:SettingsBaseUrl", "http://openparrot-settings");
            builder.UseSetting("OpenParrot:Skills:RootPath", Path.Combine(agentsRoot, "skills"));
            builder.UseSetting("OpenParrot:RouteBaseUrl", "http://openparrot-route");
            builder.UseSetting("OpenParrot:SessionBaseUrl", "http://openparrot-session");
            builder.UseSetting("OpenParrot:Attachments:RootPath", Path.Combine(agentsRoot, "_attachments"));
            builder.UseSetting("OpenParrot:Security:ClientApiKey", "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            builder.UseSetting("OpenParrot:Security:ClientApiKeyEnabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientUserId", "integration-user");
            builder.UseSetting("OpenParrot:Security:ClientAllowedAgentIds", "jarvis,agent-1,shared-helper,alice-agent,bob-agent");
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:Security:ClientScopes", string.Join(',',
                OpenParrotSecurity.ScopeMessagesWrite,
                OpenParrotSecurity.ScopeTelegramInbound,
                OpenParrotSecurity.ScopeQuestionsWrite,
                OpenParrotCapabilities.RunsRead));
            builder.UseSetting("OpenParrot:Security:InternalScopes", string.Join(',',
                OpenParrotSecurity.ScopeAgentsRead,
                OpenParrotSecurity.ScopeAgentsWrite));
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", JwtIssuer);

            builder.ConfigureTestServices(services =>
            {
                TestAccessTokenLiveState.Add(services);
                services.RemoveAll<IUserLifecycleClient>();
                services.AddSingleton<IUserLifecycleClient>(new TestUserLifecycle());
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton(httpClientFactory);
            });
        }
    }
}
