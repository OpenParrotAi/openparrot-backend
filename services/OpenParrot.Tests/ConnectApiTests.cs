using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using OpenParrot.Shared.Skills;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ConnectApiTests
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

    private static AuthTokenResponse CreateAdminAuthTokenResponse(string refreshToken = "refresh-token-1")
    {
        var now = DateTimeOffset.UtcNow;
        return new AuthTokenResponse(
            AccessToken: IssueJwt("admin-user", UserRole.Admin),
            RefreshToken: refreshToken,
            AccessTokenExpiresAt: now.AddMinutes(30),
            RefreshTokenExpiresAt: now.AddDays(30),
            User: new UserDto(
                UserId: "admin-user",
                Email: "admin@example.com",
                DisplayName: "Admin User",
                Role: UserRole.Admin,
                Disabled: false,
                CreatedAt: now.AddDays(-7),
                UpdatedAt: now),
            SessionId: "session-1");
    }

    private static HttpResponseMessage? ChatSessionAgentResponse(HttpRequestMessage request)
    {
        if (!request.RequestUri!.AbsolutePath.StartsWith("/api/settings/agents/", StringComparison.Ordinal)) return null;
        return request.RequestUri.AbsolutePath == "/api/settings/agents/jarvis"
            ? JsonResponse(HttpStatusCode.OK, new AgentConfiguration("jarvis", "Jarvis", "", LlmProviderKind.OpenAI, "test-model", DateTimeOffset.UtcNow))
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task OwnAccountDeletion_ForwardsOnlyTheVerifiedUserToken_AndRejectsInternalCallers()
    {
        var root = CreateAgentsRoot();
        var http = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.Accepted, new { status = "pending" }));
        await using var factory = new ConnectApiFactory(root, http);
        var client = factory.CreateClient();
        var token = IssueJwt("own-user", UserRole.User);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/auth/account?userId=another-user")
        { Content = JsonContent.Create(new { userId = "another-user" }) };
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var forwarded = Assert.Single(http.Requests);
        Assert.Equal("/api/identity/auth/account", forwarded.Path);
        Assert.Equal(HttpMethod.Delete, forwarded.Method);
        Assert.Null(forwarded.Body);
        Assert.Equal($"Bearer {token}", forwarded.Headers["Authorization"]);
        client.DefaultRequestHeaders.Authorization = null;
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("/api/auth/account")).StatusCode);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task ChatSessions_UseAuthenticatedUserAndEnforceAgentAccess()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request => ChatSessionAgentResponse(request) ?? (request.RequestUri!.AbsolutePath == "/api/route/chat-activity"
            ? JsonResponse(HttpStatusCode.OK, Array.Empty<string>())
            : JsonResponse(HttpStatusCode.OK, new CursorPage<ChatSessionRecord>([], null))));
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
        using var response = await client.GetAsync("/api/agents/jarvis/chat-sessions?userId=user-bob&limit=10");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(httpFactory.Requests, x => x.Path == "/api/agents/jarvis/chat-sessions");
        Assert.Contains("userId=user-alice", forwarded.Query);
        Assert.DoesNotContain("user-bob", forwarded.Query);
        using var denied = await client.PostAsync("/api/agents/unassigned-agent/chat-sessions", null);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/agents/unassigned-agent/chat-sessions");
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task ChatNavigation_UsesVerifiedUserAndForwardsFiltersAndConflictResponses()
    {
        var root = CreateAgentsRoot();
        var http = new RecordingHttpClientFactory(request => ChatSessionAgentResponse(request)
            ?? (request.Method == HttpMethod.Get ? JsonResponse(HttpStatusCode.OK, Array.Empty<ChatNavigationGroup>())
                : JsonResponse(HttpStatusCode.Conflict, new { error = "Chat group changed." })));
        await using var factory = new ConnectApiFactory(root, http, settingsBaseUrl: "http://openparrot-settings");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
        using var read = await client.GetAsync("/api/agents/jarvis/chat-navigation?userId=user-bob&search=A%26B");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var forwarded = Assert.Single(http.Requests, x => x.Path == "/api/agents/jarvis/chat-navigation");
        Assert.Contains("userId=user-alice", forwarded.Query);
        Assert.Contains("search=A%26B", forwarded.Query);
        Assert.DoesNotContain("user-bob", forwarded.Query);
        using var move = await client.PostAsJsonAsync("/api/agents/jarvis/chat-navigation/groups/unassigned/move?userId=user-bob",
            new ChatNavigationMove(0, "chat", "up"));
        Assert.Equal(HttpStatusCode.Conflict, move.StatusCode);
        var moved = Assert.Single(http.Requests, x => x.Path.EndsWith("/chat-navigation/groups/unassigned/move"));
        Assert.Contains("userId=user-alice", moved.Query);
        Assert.DoesNotContain("user-bob", moved.Query);
        Assert.Contains("chatSessionId", moved.Body);
        using var denied = await client.GetAsync("/api/agents/unassigned-agent/chat-navigation");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.DoesNotContain(http.Requests, x => x.Path == "/api/agents/unassigned-agent/chat-navigation");
        using var invalidGroup = await client.PatchAsJsonAsync("/api/agents/jarvis/chat-navigation/groups/not-a-group",
            new ChatNavigationGroupUpdate(0, true));
        Assert.Equal(HttpStatusCode.BadRequest, invalidGroup.StatusCode);
        Assert.DoesNotContain(http.Requests, x => x.Path.EndsWith("/groups/not-a-group"));
        var longSearch = new string('x', 121);
        using var invalidSearch = await client.GetAsync("/api/agents/jarvis/chat-navigation?search=" + longSearch);
        Assert.Equal(HttpStatusCode.BadRequest, invalidSearch.StatusCode);
        Assert.DoesNotContain(http.Requests, x => x.Query.Contains(longSearch));
        client.DefaultRequestHeaders.Authorization = null;
        using var anonymous = await client.GetAsync("/api/agents/jarvis/chat-navigation");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Directory.Delete(root, true);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ProjectChats_ForwardsSessionFailureWithoutThrowing(HttpStatusCode status)
    {
        var root = CreateAgentsRoot();
        var projectId = Guid.NewGuid().ToString("N");
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.RequestUri!.AbsolutePath == $"/api/settings/users/user-alice/projects/{projectId}"
                ? JsonResponse(HttpStatusCode.OK, new { projectId })
                : new HttpResponseMessage(status));
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        using var response = await client.GetAsync($"/api/projects/{projectId}/chats?userId=user-bob");

        Assert.Equal(status, response.StatusCode);
        var forwarded = Assert.Single(httpFactory.Requests, x => x.Path == $"/api/projects/{projectId}/chats");
        Assert.Contains("userId=user-alice", forwarded.Query);
        Assert.DoesNotContain("user-bob", forwarded.Query);
        Directory.Delete(root, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectChats_ReturnsEmptyOrAccessibleChatsOnly(bool withChats)
    {
        var root = CreateAgentsRoot();
        var projectId = Guid.NewGuid().ToString("N");
        ChatSessionRecord[] rows = withChats
            ? [new("allowed-chat", "jarvis", "Allowed", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, ProjectId: projectId),
               new("denied-chat", "unassigned-agent", "Denied", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, ProjectId: projectId)]
            : [];
        var httpFactory = new RecordingHttpClientFactory(request => ChatSessionAgentResponse(request)
            ?? (request.RequestUri!.AbsolutePath == $"/api/settings/users/user-alice/projects/{projectId}"
                ? JsonResponse(HttpStatusCode.OK, new { projectId })
                : request.RequestUri.AbsolutePath == $"/api/projects/{projectId}/chats"
                    ? JsonResponse(HttpStatusCode.OK, rows)
                    : new HttpResponseMessage(HttpStatusCode.NotFound)));
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        using var response = await client.GetAsync($"/api/projects/{projectId}/chats");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<ChatSessionRecord[]>(JsonOptions);
        Assert.NotNull(result);
        if (withChats) Assert.Equal("allowed-chat", Assert.Single(result).ChatSessionId);
        else Assert.Empty(result);
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task ProjectChats_RejectsForeignProjectBeforeQueryingSession()
    {
        var root = CreateAgentsRoot();
        var projectId = Guid.NewGuid().ToString("N");
        var httpFactory = new RecordingHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        using var response = await client.GetAsync($"/api/projects/{projectId}/chats");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == $"/api/projects/{projectId}/chats");
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task ChatActivity_ForwardsOnlyTheAuthenticatedUsersSelectedChat()
    {
        var root = CreateAgentsRoot();
        var factoryClient = new RecordingHttpClientFactory(request => ChatSessionAgentResponse(request)
            ?? (request.RequestUri!.AbsolutePath.EndsWith("/foreign/activity", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : request.RequestUri.AbsolutePath.EndsWith("/activity", StringComparison.Ordinal)
                ? JsonResponse(HttpStatusCode.OK, new ChatActivityStatus("tool", "run-1", "web_search"))
                : new HttpResponseMessage(HttpStatusCode.NotFound)));
        await using var factory = new ConnectApiFactory(root, factoryClient, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        using var response = await client.GetAsync("/api/agents/jarvis/chat-sessions/chat%26other/activity?userId=user-bob");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var activity = await response.Content.ReadFromJsonAsync<ChatActivityStatus>(JsonOptions);
        Assert.Equal("web_search", activity!.ToolName);
        var forwarded = Assert.Single(factoryClient.Requests, x => x.Path.EndsWith("/activity", StringComparison.Ordinal));
        Assert.Contains("chat%26other", forwarded.Path, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("userId=user-alice", forwarded.Query);
        Assert.DoesNotContain("user-bob", forwarded.Query);

        using var foreign = await client.GetAsync("/api/agents/jarvis/chat-sessions/foreign/activity");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        using var denied = await client.GetAsync("/api/agents/unassigned-agent/chat-sessions/chat/activity");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(2, factoryClient.Requests.Count(x => x.Path.EndsWith("/activity", StringComparison.Ordinal)));
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task ChatActivity_OpenApiSnapshot_DescribesOnlyTheSmallStatusContract()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        await using var factory = new ConnectApiFactory(root, httpFactory);
        using var response = await factory.CreateClient().GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var live = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var snapshotPath = Path.Combine(AppContext.BaseDirectory, "../../../../../docs/openapi/OpenParrot.Connect.openapi.json");
        var snapshot = JsonNode.Parse(File.ReadAllText(snapshotPath))!;
        const string path = "/api/agents/{agentId}/chat-sessions/{chatSessionId}/activity";
        Assert.True(JsonNode.DeepEquals(snapshot["paths"]![path], live["paths"]![path]));
        Assert.True(JsonNode.DeepEquals(snapshot["components"]!["schemas"]!["ChatActivityStatus"],
            live["components"]!["schemas"]!["ChatActivityStatus"]));
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task ChatSessions_DeleteChecksOwnershipBeforeAcquiringGate()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request => ChatSessionAgentResponse(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound));
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
        using var response = await client.DeleteAsync("/api/agents/jarvis/chat-sessions/foreign");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/route/history-compression-gates");
        Assert.DoesNotContain(httpFactory.Requests, x => x.Method == HttpMethod.Delete);
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task ChatSessions_DeleteBusyGateNeverReachesSessionDeletion()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request => ChatSessionAgentResponse(request) ?? (request.RequestUri!.AbsolutePath == "/api/route/history-compression-gates"
            ? JsonResponse(HttpStatusCode.Conflict, new { error = "chat_not_idle" })
            : JsonResponse(HttpStatusCode.OK, new { chatSessionId = "busy" })));
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
        using var response = await client.DeleteAsync("/api/agents/jarvis/chat-sessions/busy");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Method == HttpMethod.Delete);
        var gate = Assert.Single(httpFactory.Requests, x => x.Path == "/api/route/history-compression-gates");
        using var body = JsonDocument.Parse(gate.Body!);
        Assert.Equal("busy", body.RootElement.GetProperty("chatSessionId").GetString());
        Assert.Equal("user-alice", body.RootElement.GetProperty("userId").GetString());
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task ChatSessions_ExplicitChatPinsAuthenticatedIdentityAndPreservesAdmissionConflict()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request => ChatSessionAgentResponse(request)
            ?? (request.RequestUri!.AbsolutePath == "/api/route"
                ? JsonResponse(HttpStatusCode.Conflict, new { error = "chat_not_idle" })
                : JsonResponse(HttpStatusCode.OK, new { ok = true })));
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));
        using var response = await client.PostAsJsonAsync("/api/messages", new AgentRequest("jarvis", "another-user", "Hello", ChannelKind.App, DateTimeOffset.UtcNow, ChatSessionId: "selected"));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var forwarded = Assert.Single(httpFactory.Requests, x => x.Path == "/api/route");
        using var payload = JsonDocument.Parse(forwarded.Body!);
        Assert.Equal("admin-user", payload.RootElement.GetProperty("userId").GetString());
        Assert.Equal("selected", payload.RootElement.GetProperty("chatSessionId").GetString());
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task ToolPackageUpload_IsAbsentEvenForAdmin()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK,
            new { uploadId = "verified-1" }));
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        using var upload = new MultipartFormDataContent();
        upload.Add(new ByteArrayContent(Encoding.ASCII.GetBytes("PK-tool-bytes")), "package", "brave.zip");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
        using var denied = await client.PostAsync("/api/admin/settings/tool-packages/uploads", upload);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path.Contains("tool-packages", StringComparison.Ordinal));

        using var adminUpload = new MultipartFormDataContent();
        adminUpload.Add(new ByteArrayContent(Encoding.ASCII.GetBytes("PK-tool-bytes")), "package", "brave.zip");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));
        using var accepted = await client.PostAsync("/api/admin/settings/tool-packages/uploads", adminUpload);
        Assert.Equal(HttpStatusCode.NotFound, accepted.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path.Contains("tool-packages", StringComparison.Ordinal));
        foreach (var path in new[] { "/tool-packages/installations", "/tool-signers", "/tool-signers/fingerprint/revoke",
            "/tools/legacy/configuration", "/tools/legacy/runtime-config", "/tools/legacy/dependencies" })
        {
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete })
            {
                using var response = await client.SendAsync(new HttpRequestMessage(method, "/api/admin/settings" + path));
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }
        }
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path.StartsWith("/api/settings/tool", StringComparison.Ordinal));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task WorkflowResultWorkspaceEntries_UseAuthenticatedUserScope()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.RequestUri?.AbsolutePath == "/api/route/workflow-results/entries"
                ? JsonResponse(HttpStatusCode.OK, new WorkspaceDirectoryListing(
                    "workflow-results",
                    "",
                    [new WorkspaceEntry("workflow-results", "mine", "Mine", WorkspaceEntryKind.Directory, null, null, null, false)]))
                : JsonResponse(HttpStatusCode.OK, new { ok = true }));

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var response = await client.GetAsync("/api/workspaces/workflow-results/entries?path=");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var listing = await response.Content.ReadFromJsonAsync<WorkspaceDirectoryListing>(JsonOptions);
        Assert.Equal("mine", Assert.Single(listing!.Entries).Path);
        Assert.Contains(httpFactory.Requests, request =>
            request.ClientName == OpenParrotSecurity.InternalClientName
            && request.Path == "/api/route/workflow-results/entries"
            && request.Query.Contains("userId=user-alice", StringComparison.Ordinal));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task WorkflowResultWorkspaceEntries_ReportRouteFailureAsBadGateway()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.RequestUri?.AbsolutePath == "/api/route/workflow-results/entries"
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : JsonResponse(HttpStatusCode.OK, new { ok = true }));

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var response = await client.GetAsync("/api/workspaces/workflow-results/entries?path=");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        await AssertProblemCodeAsync(response, "workflow_result_upstream_rejected");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task DeleteWorkflowResult_ForwardsAuthenticatedOwnerToRoute()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.Method == HttpMethod.Delete
                && request.RequestUri?.AbsolutePath == "/api/route/workflow-results/plan-1"
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : JsonResponse(HttpStatusCode.NotFound, new { }));

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var response = await client.DeleteAsync("/api/workflow-results/plan-1");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(httpFactory.Requests, request =>
            request.ClientName == OpenParrotSecurity.InternalClientName
            && request.Method == HttpMethod.Delete
            && request.Path == "/api/route/workflow-results/plan-1"
            && request.Query.Contains("ownerUserId=user-alice", StringComparison.Ordinal));

        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("/api/workflow-results/plan-1/shares", "/api/route/workflow-results/plan-1/shares")]
    [InlineData("/api/workflows/template-1/shares", "/api/route/plan-templates/template-1/shares")]
    public async Task SharingEndpoints_DeserializeIdentityStringEnumsAndForwardAuthenticatedOwner(
        string endpoint,
        string routeEndpoint)
    {
        var root = CreateAgentsRoot();
        var now = DateTimeOffset.UtcNow;
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.Method == HttpMethod.Get
                && request.RequestUri?.AbsolutePath == "/api/identity/users")
            {
                return JsonResponse(HttpStatusCode.OK, new[]
                {
                    new UserDto(
                        "user-bob",
                        "bob@example.com",
                        "Bob",
                        UserRole.User,
                        Disabled: false,
                        CreatedAt: now,
                        UpdatedAt: now)
                });
            }

            return request.Method == HttpMethod.Post
                && request.RequestUri?.AbsolutePath == routeEndpoint
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : JsonResponse(HttpStatusCode.NotFound, new { });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            IssueJwt("user-alice", UserRole.User));

        var response = await client.PostAsJsonAsync(
            endpoint,
            new WorkflowShareCreateRequest("bob@example.com"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(httpFactory.Requests, request =>
            request.ClientName == OpenParrotSecurity.InternalClientName
            && request.Method == HttpMethod.Post
            && request.Path == routeEndpoint
            && request.Body?.Contains("\"ownerUserId\":\"user-alice\"", StringComparison.Ordinal) == true
            && request.Body.Contains("\"granteeUserId\":\"user-bob\"", StringComparison.Ordinal));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task SaveWorkflowResult_ForwardsAuthenticatedEditorAndPreservesConflictStatus()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.Method == HttpMethod.Put && request.RequestUri?.AbsolutePath == "/api/route/workflow-results/files")
            {
                return request.Content?.ReadAsStringAsync().GetAwaiter().GetResult().Contains("stale", StringComparison.Ordinal) == true
                    ? JsonResponse(HttpStatusCode.Conflict, new { error = "The workflow result changed after it was opened." })
                    : JsonResponse(HttpStatusCode.OK, new WorkspaceFilePreview(
                        "workflow-results", "shared/plan-1/notes.md", "notes.md", "text/markdown", 7,
                        DateTimeOffset.UtcNow, false, "updated", "version-2"));
            }
            return JsonResponse(HttpStatusCode.NotFound, new { });
        });
        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var response = await client.PutAsJsonAsync("/api/workspaces/workflow-results/files",
            new WorkspaceFileSaveRequest("shared/plan-1/notes.md", "updated", "version-1"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(httpFactory.Requests, request => request.Path == "/api/route/workflow-results/files"
            && request.Method == HttpMethod.Put
            && request.Query.Contains("userId=user-alice", StringComparison.Ordinal)
            && request.Body?.Contains("version-1", StringComparison.Ordinal) == true);

        var conflict = await client.PutAsJsonAsync("/api/workspaces/workflow-results/files",
            new WorkspaceFileSaveRequest("shared/plan-1/notes.md", "updated", "stale"), JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task CreateSkill_AllowsNormalUser_AndForcesAuthenticatedOwnership()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/skills"
                && request.Method == HttpMethod.Post)
            {
                return JsonResponse(HttpStatusCode.Created, new SkillRecord(
                    "daily-brief",
                    "Prepare a daily brief.",
                    "# Daily brief",
                    DateTimeOffset.UtcNow,
                    OwnerUserId: "user-alice",
                    SkillType: SkillType.UserSkill));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            IssueJwt("user-alice", UserRole.User));

        var response = await client.PostAsJsonAsync("/api/skills", new SkillCreate(
            Name: "daily-brief",
            Description: "Prepare a daily brief.",
            Markdown: "# Daily brief",
            OwnerUserId: "another-user",
            SkillType: SkillType.UserSkill), JsonOptions);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal("user-alice", created!.OwnerUserId);
        Assert.Contains(httpFactory.Requests, request =>
            request.Host == "openparrot-settings"
            && request.Path == "/api/settings/skills"
            && request.Method == HttpMethod.Post
            && request.Body?.Contains("\"ownerUserId\":\"user-alice\"", StringComparison.Ordinal) == true
            && !request.Body.Contains("another-user", StringComparison.Ordinal));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GlobalSkillEditor_CanEditContent_ButCannotTakeOwnershipOrDelete()
    {
        var root = CreateAgentsRoot();
        var existing = new SkillRecord(
            "shared-brief",
            "Original description",
            "# Original",
            DateTimeOffset.UtcNow,
            OwnerUserId: "user-alice",
            Synonyms: ["brief"],
            Availability: SkillAvailability.Global,
            Editability: SkillEditability.Global,
            AgentAllowance: SkillAgentAllowance.AllowanceRequired,
            SkillType: SkillType.UserSkill);
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents")
            {
                return JsonResponse(HttpStatusCode.OK, Array.Empty<AgentConfigurationSummary>());
            }

            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/skills/shared-brief")
            {
                if (request.Method == HttpMethod.Get)
                {
                    return JsonResponse(HttpStatusCode.OK, existing);
                }

                if (request.Method == HttpMethod.Put)
                {
                    return JsonResponse(HttpStatusCode.OK, existing with
                    {
                        Description = "Updated description",
                        Markdown = "# Updated"
                    });
                }

                if (request.Method == HttpMethod.Delete)
                {
                    return JsonResponse(HttpStatusCode.NoContent, new { });
                }
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/skills/shared-brief/deletion-impact")
            {
                return JsonResponse(HttpStatusCode.OK, new DeletionImpact("skill", "shared-brief", [], 0));
            }

            return JsonResponse(HttpStatusCode.NotFound, new { });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            IssueJwt("user-bob", UserRole.User));

        var updateResponse = await client.PutAsJsonAsync("/api/skills/shared-brief", new SkillUpsert(
            Description: "Updated description",
            Markdown: "# Updated",
            OwnerUserId: "user-bob",
            Synonyms: ["stolen"],
            Availability: SkillAvailability.User,
            Editability: SkillEditability.User,
            AgentAllowance: SkillAgentAllowance.AlwaysAllowed,
            SkillType: SkillType.AgentSkill), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var forwardedUpdate = Assert.Single(httpFactory.Requests, request =>
            request.Host == "openparrot-settings"
            && request.Path == "/api/settings/skills/shared-brief"
            && request.Method == HttpMethod.Put);
        using (var body = JsonDocument.Parse(forwardedUpdate.Body!))
        {
            var rootElement = body.RootElement;
            Assert.Equal("user-alice", rootElement.GetProperty("ownerUserId").GetString());
            Assert.Equal(JsonValueKind.Null, rootElement.GetProperty("synonyms").ValueKind);
            Assert.Equal(JsonValueKind.Null, rootElement.GetProperty("availability").ValueKind);
            Assert.Equal(JsonValueKind.Null, rootElement.GetProperty("editability").ValueKind);
            Assert.Equal(JsonValueKind.Null, rootElement.GetProperty("agentAllowance").ValueKind);
            Assert.Equal(JsonValueKind.Null, rootElement.GetProperty("skillType").ValueKind);
        }

        var impactResponse = await client.GetAsync("/api/skills/shared-brief/deletion-impact");
        Assert.Equal(HttpStatusCode.NotFound, impactResponse.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Path == "/api/settings/skills/shared-brief/deletion-impact");

        var deleteResponse = await client.DeleteAsync("/api/skills/shared-brief");
        Assert.Equal(HttpStatusCode.Forbidden, deleteResponse.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, request =>
            request.Path == "/api/settings/skills/shared-brief" && request.Method == HttpMethod.Delete);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PasswordResetRequest_ReturnsNeutralResponse_AndDispatchesKnownUser()
    {
        var root = CreateAgentsRoot();
        var now = DateTimeOffset.UtcNow;
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-identity" && request.RequestUri.AbsolutePath == "/api/identity/auth/password-reset-requests")
            {
                return JsonResponse(HttpStatusCode.OK, new PasswordResetIssueResponse(
                    Token: "reset-token-1",
                    UserId: "user-alice",
                    Email: "alice@example.com",
                    DisplayName: "Alice",
                    ExpiresAt: now.AddMinutes(10)));
            }

            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/channels/email/system-password-reset")
            {
                return JsonResponse(HttpStatusCode.OK, new EmailAccountSettingsRecord(
                    AccountId: "system-password-reset",
                    DisplayName: "Password reset sender",
                    Enabled: true,
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    ImapUseSsl: true,
                    ImapUsername: "reset",
                    HasImapPassword: true,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 587,
                    SmtpSecurity: "StartTls",
                    SmtpUsername: "reset",
                    HasSmtpPassword: true,
                    FromAddress: "reset@example.com",
                    UpdatedAt: now));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:IdentityBaseUrl"] = "http://openparrot-identity"
        };

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings", extraSettings: settings);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.77");

        var response = await client.PostAsJsonAsync(
            "/api/auth/password-reset-requests",
            new PasswordResetRequestRequest("alice@example.com"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PasswordResetRequestResponse>(JsonOptions);
        Assert.NotNull(body);
        Assert.Contains("If an account exists", body!.Message, StringComparison.Ordinal);
        Assert.Contains("instructions", body.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(httpFactory.Requests, request =>
            request.Host == "openparrot-identity"
            && request.Path == "/api/identity/auth/password-reset-requests"
            && request.Body!.Contains("alice@example.com", StringComparison.Ordinal)
            && request.Headers.TryGetValue(AuthRequestSecurity.ClientSourceHeader, out var source)
            && source.Length == 64
            && source.All(Uri.IsHexDigit)
            && !string.Equals(source, AuthRequestSecurity.HashPartition("203.0.113.77"), StringComparison.Ordinal));
        Assert.Contains(httpFactory.Requests, request =>
            request.Host == "openparrot-settings"
            && request.Path == "/api/settings/channels/email/system-password-reset");
        await WaitUntilAsync(() => httpFactory.Requests.Any(request =>
            request.Host == "openparrot-egress"
            && request.Path == "/api/egress/channels/email/send"), TimeSpan.FromSeconds(3));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PasswordResetRequest_ReturnsSameNeutralResponse_ForUnknownEmail()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-identity" && request.RequestUri.AbsolutePath == "/api/identity/auth/password-reset-requests")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:IdentityBaseUrl"] = "http://openparrot-identity"
        };

        await using var factory = new ConnectApiFactory(root, httpFactory, extraSettings: settings);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/auth/password-reset-requests",
            new PasswordResetRequestRequest("unknown@example.com"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PasswordResetRequestResponse>(JsonOptions);
        Assert.NotNull(body);
        Assert.Contains("If an account exists", body!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Host == "openparrot-settings");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PasswordResetRequest_PropagatesSourceRateLimitWithoutDispatchingEmail()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/identity/auth/password-reset-requests")
            {
                var response = JsonResponse(HttpStatusCode.TooManyRequests, new { error = "rate limited" });
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
                response.Headers.TryAddWithoutValidation(AuthRequestSecurity.RateLimitPolicyHeader, "PasswordResetRequestSource");
                return response;
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });
        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:IdentityBaseUrl"] = "http://openparrot-identity"
        };
        await using var factory = new ConnectApiFactory(root, httpFactory, extraSettings: settings);
        var response = await factory.CreateClient().PostAsJsonAsync(
            "/api/auth/password-reset-requests",
            new PasswordResetRequestRequest("alice@example.com"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), response.Headers.RetryAfter?.Delta);
        Assert.Equal("PasswordResetRequestSource", Assert.Single(response.Headers.GetValues(AuthRequestSecurity.RateLimitPolicyHeader)));
        Assert.DoesNotContain(httpFactory.Requests, request => request.Host == "openparrot-settings");
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AuthProxy_RejectsOversizedBodyBeforeForwarding()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { ok = true }));
        await using var factory = new ConnectApiFactory(root, httpFactory, extraSettings: new Dictionary<string, string?>
        {
            ["OpenParrot:IdentityBaseUrl"] = "http://openparrot-identity"
        });
        using var body = new StringContent(
            JsonSerializer.Serialize(new { email = "alice@example.com", password = new string('x', 20_000) }),
            Encoding.UTF8,
            "application/json");
        var response = await factory.CreateClient().PostAsync("/api/auth/login", body);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Path == "/api/identity/auth/login");

        using var chunkedBody = new ChunkedJsonContent(
            JsonSerializer.Serialize(new { email = "alice@example.com", password = new string('x', 20_000) }));
        var chunkedResponse = await factory.CreateClient().PostAsync("/api/auth/login", chunkedBody);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunkedResponse.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Path == "/api/identity/auth/login");
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminStatisticsProviderBudgets_UsesCapsFromProviderSettings()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/providers")
            {
                return JsonResponse(HttpStatusCode.OK, new[]
                {
                    new ProviderSettingsRecord(
                        LlmProviderKind.OpenAI,
                        HasApiKey: true,
                        ApiKeyPreview: "**********3456",
                        AvailableModels: new[] { "gpt-4o-mini" },
                        EnabledModels: new[] { "gpt-4o-mini" },
                        ModelPricing: new[] { new ProviderModelPricingRecord("gpt-4o-mini", 0.15m, 0.60m) },
                        BaseUrl: null,
                        MonthlyMoneyCap: 20m,
                        MonthlyTokenCap: 200000,
                        UpdatedAt: DateTimeOffset.UtcNow)
                });
            }

            if (request.RequestUri?.AbsolutePath == "/api/statistics/providers/budgets")
            {
                return JsonResponse(HttpStatusCode.OK, new[]
                {
                    new StatisticsProviderBudget(
                        Provider: "openai",
                        MonthlyMoneyCap: null,
                        SpentMonthToDate: 5.44m,
                        RemainingAmount: null,
                        CapSource: ProviderBudgetSource.None,
                        MonthlyTokenCap: null,
                        UsedMonthToDateTokens: 45000,
                        RemainingTokens: null,
                        TokenCapSource: ProviderBudgetSource.None,
                        BillingSource: ProviderBudgetSource.None,
                        ExternalAvailableAmount: null,
                        ExternalTotalGrantedAmount: null,
                        LiveFetchedAt: null,
                        LiveError: null,
                        InputTokens: 25000,
                        OutputTokens: 20000,
                        RecordCount: 1,
                        MonthStartUtc: DateTimeOffset.UtcNow.Date)
                });
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/admin/statistics/providers/budgets");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramWebhook_ReturnsBadRequest_ForConfiguredAgent()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/channels/telegram/webhook/jarvis")
        {
            Content = JsonContent.Create(new
            {
                update_id = 1,
                message = new
                {
                    message_id = 42,
                    text = "hello from telegram",
                    chat = new { id = 123456789L }
                }
            }, options: JsonOptions)
        };
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/route");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ReceiveInboundMessage_NewCommand_ClearsSessionWithoutRouting()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.Method == HttpMethod.Delete && request.RequestUri?.AbsolutePath == "/api/sessions/jarvis/messages")
            {
                return JsonResponse(HttpStatusCode.OK, new SessionClearResult("jarvis", "u-1", ChannelKind.App, 2, DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, extraSettings: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:ClientUserId"] = "u-1"
        });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var response = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Message: "/new",
            Channel: ChannelKind.App,
            RequestedAt: DateTimeOffset.UtcNow), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(httpFactory.Requests, x =>
            x.Path == "/api/sessions/jarvis/messages"
            && x.Query.Contains("userId=u-1", StringComparison.Ordinal)
            && x.Query.Contains("channel=App", StringComparison.Ordinal)
            && x.Method == HttpMethod.Delete);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/route");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ReceiveInboundMessage_ReturnsTooManyRequests_WhenInteractiveLimitIsExceeded()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/route")
            {
                return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest("req-interactive", "jarvis", "jarvis", DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        var settings = new Dictionary<string, string?>
        {
            [$"OpenParrot:Connect:IngressRateLimits:Policies:{ConnectIngressRateLimitPolicies.InteractiveAgentRequest}:BurstLimit"] = "1",
            [$"OpenParrot:Connect:IngressRateLimits:Policies:{ConnectIngressRateLimitPolicies.InteractiveAgentRequest}:BurstWindowSeconds"] = "60",
            [$"OpenParrot:Connect:IngressRateLimits:Policies:{ConnectIngressRateLimitPolicies.InteractiveAgentRequest}:SustainedLimit"] = "5",
            [$"OpenParrot:Connect:IngressRateLimits:Policies:{ConnectIngressRateLimitPolicies.InteractiveAgentRequest}:SustainedWindowSeconds"] = "300"
        };

        await using var factory = new ConnectApiFactory(root, httpFactory, extraSettings: settings);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var firstResponse = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Message: "hello",
            Channel: ChannelKind.App,
            RequestedAt: DateTimeOffset.UtcNow), JsonOptions);
        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);

        var secondResponse = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Message: "hello again",
            Channel: ChannelKind.App,
            RequestedAt: DateTimeOffset.UtcNow), JsonOptions);

        Assert.Equal(HttpStatusCode.TooManyRequests, secondResponse.StatusCode);
        Assert.NotNull(secondResponse.Headers.RetryAfter);
        Assert.Equal("InteractiveAgentRequest", Assert.Single(secondResponse.Headers.GetValues("X-OpenParrot-RateLimit-Policy")));
        Assert.Equal(1, httpFactory.Requests.Count(x => x.Path == "/api/route"));
        Assert.Contains(httpFactory.Requests, x => x.Path == "/api/audit/events" && x.Body?.Contains("InteractiveIngressRateLimited", StringComparison.Ordinal) == true);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ReceiveInboundMessage_StripsInternalWorkflowAndDelegationMetadata_BeforeRouting()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/route")
            {
                return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest("req-workflow-strip", "jarvis", "jarvis", DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var response = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Message: "hello",
            Channel: ChannelKind.App,
            RequestedAt: DateTimeOffset.UtcNow,
            WorkflowPlanId: "spoof-plan",
            WorkflowNodeId: "spoof-node",
            DelegationOwnerAgentId: "spoof-owner",
            DelegationParent: new StandaloneDelegationParentContext(
                "spoof-source",
                "spoof-run",
                "spoof-call",
                "spoof-message"),
            WorkflowArtifactPlanId: "spoof-artifact-plan",
            WorkflowArtifactNodeId: "spoof-artifact-node"), JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var routeCall = Assert.Single(httpFactory.Requests, x => x.Path == "/api/route");
        var forwarded = JsonSerializer.Deserialize<AgentRequest>(routeCall.Body!, JsonOptions);
        Assert.NotNull(forwarded);
        Assert.Null(forwarded!.WorkflowPlanId);
        Assert.Null(forwarded.WorkflowNodeId);
        Assert.Null(forwarded.WorkflowArtifactPlanId);
        Assert.Null(forwarded.WorkflowArtifactNodeId);
        Assert.Null(forwarded.DelegationOwnerAgentId);
        Assert.Null(forwarded.DelegationParent);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ReceiveInboundMessage_RoutesAttachments_ForDirectApiRequests()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/route")
            {
                return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest("req-attachment", "jarvis", "jarvis", DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:IdentityBaseUrl"] = "http://openparrot-identity"
        };

        await using var factory = new ConnectApiFactory(root, httpFactory, extraSettings: settings);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var response = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Message: string.Empty,
            Channel: ChannelKind.App,
            RequestedAt: DateTimeOffset.UtcNow,
            Attachments:
            [
                new MessageAttachment("att-1", AttachmentKind.Image, "image/png", "aGVsbG8=", "diagram.png", 5)
            ]), JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var routeCall = Assert.Single(httpFactory.Requests, x => x.Path == "/api/route");
        Assert.Contains("\"attachments\":[", routeCall.Body!, StringComparison.Ordinal);
        Assert.Contains("\"attachmentId\":\"att-1\"", routeCall.Body!, StringComparison.Ordinal);
        Assert.Contains("\"mediaType\":\"image/png\"", routeCall.Body!, StringComparison.Ordinal);
        Assert.Contains("\"base64Data\":\"aGVsbG8=\"", routeCall.Body!, StringComparison.Ordinal);
        Assert.Contains("\"storagePath\":", routeCall.Body!, StringComparison.Ordinal);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetAgent_IsOutsideReviewedClientSurface()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    AgentId: "jarvis",
                    DisplayName: "Jarvis",
                    Description: "settings-backed",
                    Provider: LlmProviderKind.OpenAI,
                    Model: "gpt-5.4-mini",
                    UpdatedAt: DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var response = await client.GetAsync("/api/agents/jarvis");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/settings/agents/jarvis");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UpsertAgent_IgnoresLegacySystemPrompt_AndDoesNotForwardIt()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis"
                ? JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    AgentId: "jarvis",
                    DisplayName: "Jarvis",
                    Description: "settings-backed",
                    Provider: LlmProviderKind.OpenAI,
                    Model: "gpt-5.4-mini",
                    UpdatedAt: DateTimeOffset.UtcNow))
                : JsonResponse(HttpStatusCode.OK, new { ok = true }));

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PutAsJsonAsync("/api/agents/jarvis", new
        {
            displayName = "Jarvis",
            description = "settings-backed",
            provider = LlmProviderKind.OpenAI,
            model = "gpt-5.4-mini",
            systemPrompt = "Legacy prompt must be ignored."
        }, JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("systemPrompt", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        var settingsRequest = Assert.Single(httpFactory.Requests, request =>
            request.Path == "/api/settings/agents/jarvis" && request.Method == HttpMethod.Put);
        Assert.DoesNotContain("systemPrompt", settingsRequest.Body, StringComparison.OrdinalIgnoreCase);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PostMessage_SettingsAccessDenied_ReturnsForbiddenWithoutEnqueueOrReflection()
    {
        var root = CreateAgentsRoot();
        try
        {
            var httpFactory = new RecordingHttpClientFactory(request =>
                request.RequestUri?.Host == "openparrot-settings"
                    ? JsonResponse(HttpStatusCode.Forbidden, new { error = "test-secret-do-not-reflect" })
                    : JsonResponse(HttpStatusCode.OK, new { ok = true }));
            await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
            using var response = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
                "jarvis", "ignored", "hello", ChannelKind.App, DateTimeOffset.UtcNow), JsonOptions);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.DoesNotContain("test-secret-do-not-reflect", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.DoesNotContain(httpFactory.Requests, request => request.Path == "/api/route");
            Assert.Single(httpFactory.Requests, request => request.Path == "/api/settings/agents/jarvis");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task UserJwt_ListAndMessage_AreRestrictedToAssignedAgents()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings")
            {
                if (request.RequestUri.AbsolutePath == "/api/settings/agents" && request.RequestUri.Query.Contains("forUserId=user-alice", StringComparison.Ordinal))
                {
                    return JsonResponse(HttpStatusCode.OK, new[]
                    {
                        new AgentConfigurationSummary("shared-helper", "Shared Helper", "Shared helper description", LlmProviderKind.OpenAI, "gpt-5.4-mini", DateTimeOffset.UtcNow)
                    });
                }

                if (request.RequestUri.AbsolutePath == "/api/settings/agents/shared-helper")
                {
                    return request.RequestUri.Query.Contains("forUserId=user-alice", StringComparison.Ordinal)
                        ? JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                            "shared-helper",
                            "Shared Helper",
                            "Shared",
                            LlmProviderKind.OpenAI,
                            "gpt-5.4-mini", DateTimeOffset.UtcNow))
                        : JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                            "shared-helper",
                            "Shared Helper",
                            "Shared",
                            LlmProviderKind.OpenAI,
                            "gpt-5.4-mini", DateTimeOffset.UtcNow));
                }

                if (request.RequestUri.AbsolutePath == "/api/settings/agents/unassigned-helper")
                {
                    return request.RequestUri.Query.Contains("forUserId=user-alice", StringComparison.Ordinal)
                        ? new HttpResponseMessage(HttpStatusCode.NotFound)
                        : JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                            "unassigned-helper",
                            "Unassigned Helper",
                            "Unassigned",
                            LlmProviderKind.OpenAI,
                            "gpt-5.4-mini", DateTimeOffset.UtcNow));
                }
            }

            if (request.RequestUri?.AbsolutePath == "/api/route")
            {
                return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest("req-assigned", "shared-helper", "user-alice", DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var listResponse = await client.GetFromJsonAsync<List<AgentConfigurationSummary>>("/api/agents", JsonOptions);
        Assert.NotNull(listResponse);
        Assert.Equal(["shared-helper"], listResponse!.Select(x => x.AgentId).ToArray());

        var allowedResponse = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
            AgentId: "shared-helper",
            UserId: "ignored",
            Message: "hello",
            Channel: ChannelKind.Web,
            RequestedAt: DateTimeOffset.UtcNow), JsonOptions);
        Assert.Equal(HttpStatusCode.Accepted, allowedResponse.StatusCode);

        var deniedResponse = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
            AgentId: "unassigned-helper",
            UserId: "ignored",
            Message: "hello",
            Channel: ChannelKind.Web,
            RequestedAt: DateTimeOffset.UtcNow), JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, deniedResponse.StatusCode);

        Assert.Single(httpFactory.Requests, x => x.Path == "/api/route");
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task BackofficeAgent_IsRejectedForMessagesTasksAndJobs()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/agents/backoffice-helper")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    "backoffice-helper",
                    "Backoffice Helper",
                    "Workflow worker",
                    LlmProviderKind.OpenAI,
                    "gpt-5.4-mini", DateTimeOffset.UtcNow)
                {
                    Kind = AgentKind.BackofficeAgent
                });
            }

            if (request.RequestUri?.Host == "openparrot-session" && request.RequestUri.AbsolutePath == "/api/tasks")
            {
                return JsonResponse(HttpStatusCode.Created, new AgentTask(
                    "task-1",
                    "backoffice-helper",
                    "user-alice",
                    "Title",
                    "Description",
                    AgentTaskStatus.Backlog,
                    DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/agents/backoffice-helper/jobs")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentJobsStructuredDocument("backoffice-helper", [], DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.AbsolutePath == "/api/route")
            {
                return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest("req-backoffice", "backoffice-helper", "user-alice", DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");

        var messageClient = factory.CreateClient();
        messageClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var messageResponse = await messageClient.PostAsJsonAsync("/api/messages", new AgentRequest(
            "backoffice-helper",
            "user-alice",
            "hello",
            ChannelKind.Web,
            DateTimeOffset.UtcNow), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, messageResponse.StatusCode);

        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var taskResponse = await internalClient.PostAsJsonAsync("/api/tasks", new AgentTaskCreate(
            "user-alice",
            "backoffice-helper",
            "Title",
            "Description"), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, taskResponse.StatusCode);

        var jobsResponse = await internalClient.GetAsync("/api/agents/backoffice-helper/jobs");
        Assert.Equal(HttpStatusCode.BadRequest, jobsResponse.StatusCode);

        Assert.DoesNotContain(httpFactory.Requests, request => request.Host == "openparrot-route");
        Assert.DoesNotContain(httpFactory.Requests, request => request.Host == "openparrot-session");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task WorkflowTemplates_AllowBackofficeTargets_ButRejectBackofficeOwner()
    {
        var root = CreateAgentsRoot();
        var forwardedTemplates = 0;
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/agents/user-owner")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    "user-owner",
                    "User Owner",
                    "Visible owner",
                    LlmProviderKind.OpenAI,
                    "gpt-5.4-mini", DateTimeOffset.UtcNow)
                {
                    DelegationAllowlist = ["backoffice-helper"]
                });
            }

            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/agents/backoffice-helper")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    "backoffice-helper",
                    "Backoffice Helper",
                    "Workflow worker",
                    LlmProviderKind.OpenAI,
                    "gpt-5.4-mini", DateTimeOffset.UtcNow)
                {
                    Kind = AgentKind.BackofficeAgent
                });
            }

            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Put
                && request.RequestUri.AbsolutePath.StartsWith("/api/route/plan-templates/", StringComparison.Ordinal))
            {
                forwardedTemplates++;
                var templateId = request.RequestUri.AbsolutePath.Split('/').Last();
                return JsonResponse(HttpStatusCode.OK, new DelegationPlanTemplateDocument(
                    templateId,
                    "user-alice",
                    "user-owner",
                    "Workflow",
                    "Description",
                    "node-1",
                    [new DelegationPlanNodeSubmission("node-1", "backoffice-helper", "Do hidden work")],
                    [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)],
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var validResponse = await client.PutAsJsonAsync("/api/workflows/wf-1", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "user-owner",
            "Workflow",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "backoffice-helper", "Do hidden work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, validResponse.StatusCode);
        Assert.Equal(1, forwardedTemplates);

        var missingFinalNodeResponse = await client.PutAsJsonAsync("/api/workflows/wf-missing-final", new
        {
            ownerUserId = "user-alice",
            ownerAgentId = "user-owner",
            name = "Missing Final Node",
            description = "Description",
            outputNodeIds = Array.Empty<string>(),
            nodes = new[] { new DelegationPlanNodeSubmission("node-1", "backoffice-helper", "Do hidden work") },
            layout = new[] { new DelegationPlanTemplateNodeLayout("node-1", 0, 0) }
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, missingFinalNodeResponse.StatusCode);
        await AssertProblemCodeAsync(missingFinalNodeResponse, "workflow_template_invalid");
        Assert.Equal(1, forwardedTemplates);

        var unknownFinalNodeResponse = await client.PutAsJsonAsync("/api/workflows/wf-unknown-final", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "user-owner",
            "Unknown Final Node",
            "Description",
            "missing-node",
            [new DelegationPlanNodeSubmission("node-1", "backoffice-helper", "Do hidden work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, unknownFinalNodeResponse.StatusCode);
        await AssertProblemCodeAsync(unknownFinalNodeResponse, "workflow_template_invalid");
        Assert.Equal(1, forwardedTemplates);

        var invalidNodeNameResponse = await client.PutAsJsonAsync("/api/workflows/wf-invalid-node-name", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "user-owner",
            "Invalid Node Name",
            "Description",
            "Research Notes",
            [new DelegationPlanNodeSubmission("Research Notes", "backoffice-helper", "Do hidden work")],
            [new DelegationPlanTemplateNodeLayout("Research Notes", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, invalidNodeNameResponse.StatusCode);
        await AssertProblemCodeAsync(invalidNodeNameResponse, "workflow_template_invalid");
        Assert.Equal(1, forwardedTemplates);

        var invalidResponse = await client.PutAsJsonAsync("/api/workflows/wf-2", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "backoffice-helper",
            "Invalid Workflow",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "user-owner", "Do visible work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
        Assert.Equal(1, forwardedTemplates);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task WorkflowTemplateUpsert_RejectsTargetOutsideAllowlist_ForAllPrincipals()
    {
        var root = CreateAgentsRoot();
        var forwardedTemplates = 0;
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/agents/user-owner")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    "user-owner",
                    "User Owner",
                    "Visible owner",
                    LlmProviderKind.OpenAI,
                    "gpt-5.4-mini", DateTimeOffset.UtcNow)
                {
                    DelegationAllowlist = ["backoffice-helper"]
                });
            }

            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents"
                && request.RequestUri.Query.Contains("forUserId=user-alice", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new[]
                {
                    new AgentConfigurationSummary("user-owner", "User Owner", "Visible owner", LlmProviderKind.OpenAI, "gpt-5.4-mini", DateTimeOffset.UtcNow)
                });
            }

            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsolutePath.StartsWith("/api/route/plan-templates/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Put
                && request.RequestUri.AbsolutePath.StartsWith("/api/route/plan-templates/", StringComparison.Ordinal))
            {
                forwardedTemplates++;
                var templateId = request.RequestUri.AbsolutePath.Split('/').Last();
                return JsonResponse(HttpStatusCode.OK, new DelegationPlanTemplateDocument(
                    templateId,
                    "user-alice",
                    "user-owner",
                    "Workflow",
                    "Description",
                    "node-1",
                    [new DelegationPlanNodeSubmission("node-1", "backoffice-helper", "Do hidden work")],
                    [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)],
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");

        var unlistedTargetRequest = new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "user-owner",
            "Unlisted Target",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "unlisted-agent", "Do work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]);

        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var internalResponse = await internalClient.PutAsJsonAsync("/api/workflows/wf-unlisted", unlistedTargetRequest, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, internalResponse.StatusCode);
        await AssertProblemCodeAsync(internalResponse, "delegation_target_not_allowed");

        var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));
        var adminResponse = await adminClient.PutAsJsonAsync("/api/workflows/wf-unlisted", unlistedTargetRequest, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, adminResponse.StatusCode);
        await AssertProblemCodeAsync(adminResponse, "delegation_target_not_allowed");

        var userClient = factory.CreateClient();
        userClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));
        var userResponse = await userClient.PutAsJsonAsync("/api/workflows/wf-unlisted", unlistedTargetRequest, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, userResponse.StatusCode);
        await AssertProblemCodeAsync(userResponse, "delegation_target_not_allowed");

        Assert.Equal(0, forwardedTemplates);

        // An allowlisted target saved by the owner user still forwards to Route.
        var validUserResponse = await userClient.PutAsJsonAsync("/api/workflows/wf-listed", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "user-owner",
            "Listed Target",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "backoffice-helper", "Do hidden work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, validUserResponse.StatusCode);
        Assert.Equal(1, forwardedTemplates);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task WorkflowTemplateRun_EnforcesAllowlist_ButGetListRunsDeleteDoNot()
    {
        var root = CreateAgentsRoot();
        var forwardedRuns = 0;
        var staleTemplate = new DelegationPlanTemplateDocument(
            "wf-stale",
            "user-alice",
            "user-owner",
            "Stale Workflow",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "stale-agent", "Do work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/agents/user-owner")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    "user-owner",
                    "User Owner",
                    "Visible owner",
                    LlmProviderKind.OpenAI,
                    "gpt-5.4-mini", DateTimeOffset.UtcNow)
                {
                    DelegationAllowlist = ["allowed-agent"]
                });
            }

            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents"
                && request.RequestUri.Query.Contains("forUserId=user-alice", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new[]
                {
                    new AgentConfigurationSummary("user-owner", "User Owner", "Visible owner", LlmProviderKind.OpenAI, "gpt-5.4-mini", DateTimeOffset.UtcNow)
                });
            }

            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsolutePath == "/api/route/plan-templates/wf-stale")
            {
                return JsonResponse(HttpStatusCode.OK, staleTemplate);
            }

            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsolutePath == "/api/route/plan-templates/wf-stale/runs")
            {
                return JsonResponse(HttpStatusCode.OK, Array.Empty<DelegationPlanDocument>());
            }

            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Post
                && request.RequestUri.AbsolutePath == "/api/route/plan-templates/wf-stale/run")
            {
                forwardedRuns++;
                return JsonResponse(HttpStatusCode.OK, new { ok = true });
            }

            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Delete
                && request.RequestUri.AbsolutePath == "/api/route/plan-templates/wf-stale")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/workflows/wf-stale")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/workflows/wf-stale/runs")).StatusCode);
        Assert.Contains(httpFactory.Requests, request =>
            request.Path == "/api/route/plan-templates/wf-stale"
            && request.Query.Contains("viewerUserId=user-alice", StringComparison.Ordinal));
        Assert.Contains(httpFactory.Requests, request =>
            request.Path == "/api/route/plan-templates/wf-stale/runs"
            && request.Query.Contains("ownerUserId=user-alice", StringComparison.Ordinal));

        var runResponse = await client.PostAsJsonAsync("/api/workflows/wf-stale/runs", new DelegationPlanTemplateRunRequest("user-alice"), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, runResponse.StatusCode);
        await AssertProblemCodeAsync(runResponse, "delegation_target_not_allowed");
        Assert.Equal(0, forwardedRuns);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/workflows/wf-stale")).StatusCode);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task WorkflowTemplateRun_BindsAuthenticatedUserForWorkflowResultSnapshot()
    {
        var root = CreateAgentsRoot();
        var template = new DelegationPlanTemplateDocument(
            "wf-follow-up",
            "user-alice",
            "user-owner",
            "Follow-up",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "allowed-agent", "Do work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents/user-owner")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    "user-owner", "User Owner", "Visible owner", LlmProviderKind.OpenAI, "gpt-5.4-mini", DateTimeOffset.UtcNow)
                {
                    DelegationAllowlist = ["allowed-agent"]
                });
            }
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents")
            {
                return JsonResponse(HttpStatusCode.OK, new[]
                {
                    new AgentConfigurationSummary("user-owner", "User Owner", "Visible owner", LlmProviderKind.OpenAI, "gpt-5.4-mini", DateTimeOffset.UtcNow)
                });
            }
            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsolutePath == "/api/route/plan-templates/wf-follow-up")
            {
                return JsonResponse(HttpStatusCode.OK, template);
            }
            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Post
                && request.RequestUri.AbsolutePath == "/api/route/plan-templates/wf-follow-up/run")
            {
                return JsonResponse(HttpStatusCode.OK, new { planId = "new-plan" });
            }
            return JsonResponse(HttpStatusCode.NotFound, new { });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var response = await client.PostAsJsonAsync(
            "/api/workflows/wf-follow-up/runs",
            new DelegationPlanTemplateRunRequest(
                UserId: "spoofed-user",
                ExecutionAgentId: "user-owner",
                WorkflowResultPlanId: "source-plan"), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(httpFactory.Requests, request => request.Method == HttpMethod.Post
            && request.Path == "/api/route/plan-templates/wf-follow-up/run");
        Assert.Contains("\"userId\":\"user-alice\"", forwarded.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("spoofed-user", forwarded.Body, StringComparison.Ordinal);
        Assert.Contains("\"workflowResultPlanId\":\"source-plan\"", forwarded.Body, StringComparison.Ordinal);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task WorkflowTemplateRuns_GlobalTemplateUsesCurrentViewerScope_AndRequiresUserIdentity()
    {
        var root = CreateAgentsRoot();
        var globalTemplate = new DelegationPlanTemplateDocument(
            "wf-global",
            "user-bob",
            "user-owner",
            "Global Workflow",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "worker", "Do work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            Availability: WorkflowAvailability.Global);
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsolutePath == "/api/route/plan-templates/wf-global")
            {
                return JsonResponse(HttpStatusCode.OK, globalTemplate);
            }
            if (request.RequestUri?.Host == "openparrot-route"
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsolutePath == "/api/route/plan-templates/wf-global/runs")
            {
                return JsonResponse(HttpStatusCode.OK, Array.Empty<DelegationPlanDocument>());
            }
            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var userClient = factory.CreateClient();
        userClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var response = await userClient.GetAsync("/api/workflows/wf-global/runs");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty((await response.Content.ReadFromJsonAsync<IReadOnlyList<DelegationPlanDocument>>(JsonOptions))!);
        Assert.Contains(httpFactory.Requests, request =>
            request.Path == "/api/route/plan-templates/wf-global"
            && request.Query.Contains("viewerUserId=user-alice", StringComparison.Ordinal));
        Assert.Contains(httpFactory.Requests, request =>
            request.Path == "/api/route/plan-templates/wf-global/runs"
            && request.Query.Contains("ownerUserId=user-alice", StringComparison.Ordinal));

        var callsBeforeIdentityFailure = httpFactory.Requests.Count;
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        Assert.Equal(HttpStatusCode.Forbidden, (await internalClient.GetAsync("/api/workflows/wf-global/runs")).StatusCode);
        Assert.Equal(callsBeforeIdentityFailure, httpFactory.Requests.Count);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task DelegationTargets_ReturnsAllowlistEntries_FiltersUnknown_AndChecksAssignment()
    {
        var root = CreateAgentsRoot();
        var scribeAvatarUpdatedAt = new DateTimeOffset(2026, 4, 24, 12, 30, 0, TimeSpan.Zero);
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/agents/jarvis")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    "jarvis",
                    "Jarvis",
                    "Owner agent",
                    LlmProviderKind.OpenAI,
                    "gpt-5.4-mini", DateTimeOffset.UtcNow)
                {
                    DelegationAllowlist = ["scribe", "ghost"]
                });
            }

            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/agents/scribe")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    "scribe",
                    "Scribe",
                    "Backoffice worker",
                    LlmProviderKind.OpenAI,
                    "gpt-5.4-mini", DateTimeOffset.UtcNow)
                {
                    Kind = AgentKind.BackofficeAgent,
                    AvatarUpdatedAt = scribeAvatarUpdatedAt
                });
            }

            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/agents/ghost")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/agents/other-agent")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");

        var userClient = factory.CreateClient();
        userClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var assignedResponse = await userClient.GetAsync("/api/agents/jarvis/delegation-targets");
        Assert.Equal(HttpStatusCode.OK, assignedResponse.StatusCode);
        var targets = await assignedResponse.Content.ReadFromJsonAsync<DelegationTargetOption[]>(JsonOptions);
        Assert.NotNull(targets);
        var target = Assert.Single(targets!);
        Assert.Equal("scribe", target.AgentId);
        Assert.Equal("Scribe", target.DisplayName);
        Assert.Equal(AgentKind.BackofficeAgent, target.Kind);
        Assert.Equal(scribeAvatarUpdatedAt, target.AvatarUpdatedAt);

        var unassignedResponse = await userClient.GetAsync("/api/agents/other-agent/delegation-targets");
        Assert.Equal(HttpStatusCode.NotFound, unassignedResponse.StatusCode);

        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var internalResponse = await internalClient.GetAsync("/api/agents/jarvis/delegation-targets");
        Assert.Equal(HttpStatusCode.OK, internalResponse.StatusCode);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetOwnAgents_ReturnsAssignedAgentsForCurrentUser()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents"
                && request.RequestUri.Query.Contains("forUserId=user-alpha", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new[]
                {
                    new AgentConfigurationSummary("jarvis", "Jarvis", "ops", LlmProviderKind.OpenAI, "gpt-4o-mini", DateTimeOffset.UtcNow),
                    new AgentConfigurationSummary("hacka", "Hacka", "research", LlmProviderKind.OpenAI, "gpt-4o-mini", DateTimeOffset.UtcNow)
                });
            }

            return JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alpha", UserRole.Admin));

        var response = await client.GetAsync("/api/users/me/agents");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var agents = await response.Content.ReadFromJsonAsync<List<AgentConfigurationSummary>>(JsonOptions);
        Assert.NotNull(agents);
        Assert.Equal(["jarvis", "hacka"], agents!.Select(agent => agent.AgentId).ToArray());
        Assert.Contains(httpFactory.Requests, request => request.Host == "openparrot-settings" && request.Path == "/api/settings/agents" && request.Query.Contains("forUserId=user-alpha", StringComparison.Ordinal));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UserJwt_AgentDetailEndpoints_ReturnNotFound_WhenAgentIsUnassigned()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));
        File.WriteAllText(Path.Combine(root, "jarvis", "MEMORY.md"), "# Memory\n\nRestricted note");

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings")
            {
                if (request.RequestUri.AbsolutePath == "/api/settings/agents/jarvis" && request.RequestUri.Query.Contains("forUserId=user-alice", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (request.RequestUri.AbsolutePath == "/api/settings/agents/jarvis")
                {
                    return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                        "jarvis",
                        "Jarvis",
                        "ops",
                        LlmProviderKind.OpenAI,
                        "gpt-4o-mini", DateTimeOffset.UtcNow));
                }
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var memoryResponse = await client.GetAsync("/api/agents/jarvis/memory");
        Assert.Equal(HttpStatusCode.NotFound, memoryResponse.StatusCode);

        var jobsResponse = await client.PutAsJsonAsync("/api/agents/jarvis/jobs", new AgentJobsStructuredUpsert([
            new AgentJobDocumentEntry(
                JobId: "daily-briefing",
                Name: "Daily Briefing",
                Description: "blocked",
                Schedule: "0 7 * * *",
                Message: "Blocked",
                Enabled: true)
        ]), JsonOptions);
        Assert.Equal(HttpStatusCode.NotFound, jobsResponse.StatusCode);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UserJwt_SessionAndTaskEndpoints_AreRestrictedToAssignedAgents()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings")
            {
                if (request.RequestUri.AbsolutePath == "/api/settings/agents" && request.RequestUri.Query.Contains("forUserId=user-alice", StringComparison.Ordinal))
                {
                    return JsonResponse(HttpStatusCode.OK, new[]
                    {
                        new AgentConfigurationSummary("shared-helper", "Shared Helper", "Shared helper description", LlmProviderKind.OpenAI, "gpt-5.4-mini", DateTimeOffset.UtcNow)
                    });
                }

                if (request.RequestUri.AbsolutePath == "/api/settings/agents/jarvis" && request.RequestUri.Query.Contains("forUserId=user-alice", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            }

            if (request.RequestUri?.Host == "openparrot-session")
            {
                if (request.RequestUri.AbsolutePath == "/api/tasks/task-1")
                {
                    return JsonResponse(HttpStatusCode.OK, new AgentTask(
                        TaskId: "task-1",
                        AgentId: "jarvis",
                        UserId: "user-alice",
                        Title: "Forbidden task",
                        Description: "Forbidden",
                        Status: AgentTaskStatus.Backlog,
                        CreatedAt: DateTimeOffset.UtcNow));
                }

                if (request.RequestUri.AbsolutePath == "/api/tasks")
                {
                    return JsonResponse(HttpStatusCode.OK, new CursorPage<AgentTask>(
                    [
                        new AgentTask(
                            TaskId: "task-1",
                            AgentId: "jarvis",
                            UserId: "user-alice",
                            Title: "Forbidden task",
                            Description: "Forbidden",
                            Status: AgentTaskStatus.Backlog,
                            CreatedAt: DateTimeOffset.UtcNow)
                    ]));
                }

                if (request.RequestUri.AbsolutePath == "/api/sessions/jarvis/messages")
                {
                    return JsonResponse(HttpStatusCode.OK, new[]
                    {
                        new SessionMessage(
                            MessageId: "m-1",
                            UserId: "user-alice",
                            Content: "Should not be visible",
                            Channel: ChannelKind.App,
                            Timestamp: DateTimeOffset.UtcNow)
                    });
                }
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var listResponse = await client.GetAsync("/api/tasks?userId=ignored&agentId=jarvis");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var listedTasks = await listResponse.Content.ReadFromJsonAsync<CursorPage<AgentTask>>(JsonOptions);
        Assert.NotNull(listedTasks);
        Assert.Empty(listedTasks!.Items);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/tasks" && x.Host == "openparrot-session");

        var getSessionResponse = await client.GetAsync("/api/sessions/jarvis/messages?userId=ignored&channel=App");
        Assert.Equal(HttpStatusCode.NotFound, getSessionResponse.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/sessions/jarvis/messages" && x.Host == "openparrot-session");

        var clearSessionResponse = await client.DeleteAsync("/api/sessions/jarvis/messages?userId=ignored&channel=App");
        Assert.Equal(HttpStatusCode.NotFound, clearSessionResponse.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/sessions/jarvis/messages" && x.Method == HttpMethod.Delete && x.Host == "openparrot-session");

        var runtimeInfoResponse = await client.GetAsync("/api/sessions/jarvis/runtime-info?userId=ignored&channel=App");
        Assert.Equal(HttpStatusCode.NotFound, runtimeInfoResponse.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/sessions/jarvis/runtime-info" && x.Host == "openparrot-session");

        var createTaskResponse = await client.PostAsJsonAsync("/api/tasks", new AgentTaskCreate(
            UserId: "ignored",
            AgentId: "jarvis",
            Title: "Forbidden",
            Description: "Forbidden task"), JsonOptions);
        Assert.Equal(HttpStatusCode.NotFound, createTaskResponse.StatusCode);

        var getTaskResponse = await client.GetAsync("/api/tasks/task-1?userId=ignored");
        Assert.Equal(HttpStatusCode.NotFound, getTaskResponse.StatusCode);

        var updateTaskResponse = await client.PutAsJsonAsync("/api/tasks/task-1", new AgentTaskBacklogUpdate(
            UserId: "ignored",
            AgentId: "jarvis",
            Title: "Forbidden",
            Description: "Forbidden task"), JsonOptions);
        Assert.Equal(HttpStatusCode.NotFound, updateTaskResponse.StatusCode);

        var deleteTaskResponse = await client.DeleteAsync("/api/tasks/task-1?userId=ignored");
        Assert.Equal(HttpStatusCode.NotFound, deleteTaskResponse.StatusCode);

        var dispatchTaskResponse = await client.PostAsJsonAsync("/api/tasks/task-1/dispatch", new AgentTaskDispatchRequest("ignored"), JsonOptions);
        Assert.Equal(HttpStatusCode.NotFound, dispatchTaskResponse.StatusCode);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminJwt_CanCreateTask_ForOtherAssignedUser()
    {
        var root = CreateAgentsRoot();
        var forwardedBodies = new List<string>();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents/shared-helper"
                && request.RequestUri.Query.Contains("forUserId=user-bob", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    AgentId: "shared-helper",
                    DisplayName: "Shared Helper",
                    Description: "Shared helper description",
                    Provider: LlmProviderKind.OpenAI,
                    Model: "gpt-5.4-mini",
                    UpdatedAt: DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.Host == "openparrot-session" && request.RequestUri.AbsolutePath == "/api/tasks")
            {
                forwardedBodies.Add(request.Content is null ? string.Empty : request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                return JsonResponse(HttpStatusCode.Created, new AgentTask(
                    TaskId: "task-bob-1",
                    AgentId: "shared-helper",
                    UserId: "user-bob",
                    Title: "Review notes",
                    Description: "Prepare a review",
                    Status: AgentTaskStatus.Backlog,
                    CreatedAt: DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("local-admin", UserRole.Admin));

        var response = await client.PostAsJsonAsync("/api/tasks", new AgentTaskCreate(
            UserId: "user-bob",
            AgentId: "shared-helper",
            Title: "Review notes",
            Description: "Prepare a review"), JsonOptions);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Single(forwardedBodies);
        Assert.Contains("\"userId\":\"user-bob\"", forwardedBodies[0], StringComparison.Ordinal);
        Assert.Contains("\"agentId\":\"shared-helper\"", forwardedBodies[0], StringComparison.Ordinal);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminJwt_CreateTask_RejectsAgent_NotAssignedToTargetUser()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents/jarvis"
                && request.RequestUri.Query.Contains("forUserId=user-bob", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("local-admin", UserRole.Admin));

        var response = await client.PostAsJsonAsync("/api/tasks", new AgentTaskCreate(
            UserId: "user-bob",
            AgentId: "jarvis",
            Title: "Forbidden",
            Description: "Should fail"), JsonOptions);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/tasks" && x.Host == "openparrot-session");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminJwt_DispatchTask_UsesSelectedTaskUser_WhenRouting()
    {
        var root = CreateAgentsRoot();
        var routeBodies = new List<string>();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents/shared-helper"
                && request.RequestUri.Query.Contains("forUserId=user-bob", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    AgentId: "shared-helper",
                    DisplayName: "Shared Helper",
                    Description: "Shared helper description",
                    Provider: LlmProviderKind.OpenAI,
                    Model: "gpt-5.4-mini",
                    UpdatedAt: DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.Host == "openparrot-session" && request.RequestUri.AbsolutePath == "/api/tasks/task-bob-1")
            {
                if (request.Method == HttpMethod.Get)
                {
                    return JsonResponse(HttpStatusCode.OK, new AgentTask(
                        TaskId: "task-bob-1",
                        AgentId: "shared-helper",
                        UserId: "user-bob",
                        Title: "Dispatch me",
                        Description: "Prepare a dispatch",
                        Status: AgentTaskStatus.Backlog,
                        CreatedAt: DateTimeOffset.UtcNow));
                }

                if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/api/tasks/task-bob-1/dispatch")
                {
                    return JsonResponse(HttpStatusCode.OK, new AgentTask(
                        TaskId: "task-bob-1",
                        AgentId: "shared-helper",
                        UserId: "user-bob",
                        Title: "Dispatch me",
                        Description: "Prepare a dispatch",
                        Status: AgentTaskStatus.Todos,
                        CreatedAt: DateTimeOffset.UtcNow));
                }
            }

            if (request.RequestUri?.Host == "openparrot-session" && request.RequestUri.AbsolutePath == "/api/tasks/task-bob-1/dispatch")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentTask(
                    TaskId: "task-bob-1",
                    AgentId: "shared-helper",
                    UserId: "user-bob",
                    Title: "Dispatch me",
                    Description: "Prepare a dispatch",
                    Status: AgentTaskStatus.Todos,
                    CreatedAt: DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.AbsolutePath == "/api/route")
            {
                routeBodies.Add(request.Content is null ? string.Empty : request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest("req-1", "shared-helper", "default", DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("local-admin", UserRole.Admin));

        var response = await client.PostAsJsonAsync("/api/tasks/task-bob-1/dispatch", new AgentTaskDispatchRequest("user-bob"), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(routeBodies);
        Assert.Contains("\"userId\":\"user-bob\"", routeBodies[0], StringComparison.Ordinal);
        Assert.Contains("\"agentId\":\"shared-helper\"", routeBodies[0], StringComparison.Ordinal);
        Assert.Contains("\"correlationId\":\"task:task-bob-1\"", routeBodies[0], StringComparison.Ordinal);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminJwt_CanGetTask_ForOtherAssignedUser()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents/shared-helper"
                && request.RequestUri.Query.Contains("forUserId=user-bob", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    AgentId: "shared-helper",
                    DisplayName: "Shared Helper",
                    Description: "Shared helper description",
                    Provider: LlmProviderKind.OpenAI,
                    Model: "gpt-5.4-mini",
                    UpdatedAt: DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.Host == "openparrot-session" && request.RequestUri.AbsolutePath == "/api/tasks/task-bob-1")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentTask(
                    TaskId: "task-bob-1",
                    AgentId: "shared-helper",
                    UserId: "user-bob",
                    Title: "Inspect me",
                    Description: "Read task",
                    Status: AgentTaskStatus.Backlog,
                    CreatedAt: DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("local-admin", UserRole.Admin));

        var response = await client.GetAsync("/api/tasks/task-bob-1?userId=user-bob");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var task = await response.Content.ReadFromJsonAsync<AgentTask>(JsonOptions);
        Assert.NotNull(task);
        Assert.Equal("user-bob", task!.UserId);
        Assert.Equal("shared-helper", task.AgentId);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AdminJwt_DeleteTask_RejectsTask_ForUnassignedTargetUser()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-session" && request.RequestUri.AbsolutePath == "/api/tasks/task-1")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentTask(
                    TaskId: "task-1",
                    AgentId: "jarvis",
                    UserId: "user-bob",
                    Title: "Forbidden delete",
                    Description: "Should fail",
                    Status: AgentTaskStatus.Done,
                    CreatedAt: DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/agents/jarvis"
                && request.RequestUri.Query.Contains("forUserId=user-bob", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("local-admin", UserRole.Admin));

        var response = await client.DeleteAsync("/api/tasks/task-1?userId=user-bob");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/tasks/task-1" && x.Method == HttpMethod.Delete && x.Host == "openparrot-session");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ListJobs_PinsSettingsQueryToCurrentUser()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/jobs")
            {
                return JsonResponse(HttpStatusCode.OK, new[]
                {
                    new SettingsJobRecord(
                        AgentId: "jarvis",
                        JobId: "daily-briefing",
                        Name: "Daily Briefing",
                        Description: "Morning summary",
                        Schedule: "0 9 * * 1-5",
                        Message: "Gib mir ein Morning Briefing",
                        Enabled: true,
                        TimeZone: "Europe/Berlin",
                        UpdatedAt: DateTimeOffset.UtcNow,
                        CreatorUserId: "user-123")
                });
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-123", UserRole.User));

        var response = await client.GetAsync("/api/jobs?creatorUserId=another-user");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var jobs = await response.Content.ReadFromJsonAsync<IReadOnlyList<SettingsJobRecord>>(JsonOptions);
        Assert.NotNull(jobs);
        Assert.Single(jobs!);
        Assert.Contains(httpFactory.Requests, x =>
            x.Path == "/api/settings/jobs"
            && x.Host == "openparrot-settings"
            && x.Query.Contains("creatorUserId=user-123", StringComparison.Ordinal)
            && !x.Query.Contains("another-user", StringComparison.Ordinal));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task RunDiagnostics_PreserveClientApiKeyAccess_AndUsePublicRoutes()
    {
        var root = CreateAgentsRoot();
        var now = DateTimeOffset.UtcNow;
        var run = new Run("run-1", "jarvis", "fixture-user", ChannelKind.App, RunStatus.Completed, now);
        var summary = new JobRunSummary("run-1", "jarvis", "fixture-user", ChannelKind.App, RunStatus.Completed, now);
        var otherUserSummary = new JobRunSummary("run-other-user", "jarvis", "another-user", ChannelKind.App, RunStatus.Completed, now);
        var otherAgentSummary = new JobRunSummary("run-other-agent", "not-allowed", "fixture-user", ChannelKind.App, RunStatus.Completed, now);
        var step = new RunStep("step-1", "run-1", 1, RunStepType.ModelRequest, "completed", "request", null, null, now);
        var httpFactory = new RecordingHttpClientFactory(request => request.RequestUri?.AbsolutePath switch
        {
            "/api/route/runs/by-agent/jarvis" => JsonResponse(HttpStatusCode.OK, new CursorPage<JobRunSummary>([summary, otherUserSummary, otherAgentSummary])),
            "/api/route/runs/run-1" => JsonResponse(HttpStatusCode.OK, run),
            "/api/route/runs/run-1/steps" => JsonResponse(HttpStatusCode.OK, new CursorPage<RunStep>([step])),
            _ => JsonResponse(HttpStatusCode.NotFound, new { error = "unexpected" })
        });

        await using var factory = new ConnectApiFactory(
            root,
            httpFactory,
            settingsBaseUrl: "http://openparrot-settings",
            extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Security:ClientUserId"] = "fixture-user"
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var listResponse = await client.GetAsync("/api/agents/jarvis/runs?limit=5");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var visibleRuns = await listResponse.Content.ReadFromJsonAsync<CursorPage<JobRunSummary>>(JsonOptions);
        var visibleRun = Assert.Single(visibleRuns!.Items);
        Assert.Equal("run-1", visibleRun.RunId);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/runs/run-1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/runs/run-1/steps")).StatusCode);
        Assert.Contains(httpFactory.Requests, request => request.Path == "/api/route/runs/by-agent/jarvis" && request.Query.Contains("limit=5", StringComparison.Ordinal));
        Assert.Contains(httpFactory.Requests, request => request.Path == "/api/route/runs/run-1");
        Assert.Contains(httpFactory.Requests, request => request.Path == "/api/route/runs/run-1/steps");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetRunDiagnostics_HidesAnotherUsersRun()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.RequestUri?.AbsolutePath == "/api/route/runs/run-other"
                ? JsonResponse(HttpStatusCode.OK, new Run(
                    "run-other",
                    "jarvis",
                    "user-bob",
                    ChannelKind.App,
                    RunStatus.Completed,
                    DateTimeOffset.UtcNow))
                : JsonResponse(HttpStatusCode.NotFound, new { error = "unexpected" }));

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/runs/run-other")).StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Host == "openparrot-settings");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetSessionMessages_IsOutsideReviewedClientSurface()
    {
        var root = CreateAgentsRoot();
        var timestamp = DateTimeOffset.UtcNow;
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/sessions/jarvis/messages")
            {
                return JsonResponse(HttpStatusCode.OK, new CursorPage<SessionMessage>(
                [
                    new SessionMessage(
                        MessageId: "m-1",
                        UserId: "user-123",
                        Content: "Morning briefing is ready.",
                        Channel: ChannelKind.App,
                        Timestamp: timestamp,
                        RunId: "run-1",
                        Role: SessionMessageRole.Assistant,
                        Kind: SessionMessageKind.Assistant)
                ]));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var response = await client.GetAsync("/api/sessions/jarvis/messages?userId=user-123&channel=App&limit=50");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/sessions/jarvis/messages");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task StartHistoryCompression_BindsClientUser_AndPreservesItsInternalRouteMetadata()
    {
        var root = CreateAgentsRoot();
        string? operationId = null;
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-session"
                && request.RequestUri.AbsolutePath == "/api/sessions/jarvis/history-compressions")
            {
                using var requestPayload = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                operationId = requestPayload.RootElement.GetProperty("operationId").GetString();
                var requestedUserId = requestPayload.RootElement.GetProperty("userId").GetString();
                return JsonResponse(HttpStatusCode.Accepted, new HistoryCompressionOperation(
                    operationId!, "jarvis", requestedUserId!, ChannelKind.App, HistoryCompressionStatus.Queued,
                    SnapshotSequence: 12, CompactThroughSequence: 4, RetainedTurnCount: 4, RequestedAt: DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.Host == "openparrot-route"
                && request.RequestUri.AbsolutePath == "/api/route/history-compression-gates")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.RequestUri?.Host == "openparrot-route" && request.RequestUri.AbsolutePath == "/api/route")
            {
                return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest("request-1", "jarvis", "jarvis", DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var response = await client.PostAsync("/api/sessions/jarvis/history-compressions?userId=user-123", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var sessionRequest = Assert.Single(httpFactory.Requests, request =>
            request.Host == "openparrot-session" && request.Path == "/api/sessions/jarvis/history-compressions");
        using var sessionPayload = JsonDocument.Parse(sessionRequest.Body!);
        Assert.Equal("integration-user", sessionPayload.RootElement.GetProperty("userId").GetString());

        var gateRequest = Assert.Single(httpFactory.Requests, request =>
            request.Host == "openparrot-route" && request.Path == "/api/route/history-compression-gates");
        using var gatePayload = JsonDocument.Parse(gateRequest.Body!);
        Assert.Equal("integration-user", gatePayload.RootElement.GetProperty("userId").GetString());

        var routeRequest = Assert.Single(httpFactory.Requests, request => request.Host == "openparrot-route" && request.Path == "/api/route");
        using var routePayload = JsonDocument.Parse(routeRequest.Body!);
        Assert.Equal("integration-user", routePayload.RootElement.GetProperty("userId").GetString());
        Assert.Equal((int)AgentRequestPurpose.HistoryCompression, routePayload.RootElement.GetProperty("purpose").GetInt32());
        Assert.Equal(operationId, routePayload.RootElement.GetProperty("historyCompressionOperationId").GetString());

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UserJwt_ClearSessionMessages_UsesOwnUserId_AndAppChannel()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings")
            {
                if (request.RequestUri.AbsolutePath == "/api/settings/agents/user-helper" && request.RequestUri.Query.Contains("forUserId=user-alice", StringComparison.Ordinal))
                {
                    return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                        "user-helper",
                        "User Helper",
                        "Shared",
                        LlmProviderKind.OpenAI,
                        "gpt-5.4-mini", DateTimeOffset.UtcNow));
                }
            }

            if (request.RequestUri?.AbsolutePath == "/api/sessions/user-helper/messages" && request.Method == HttpMethod.Delete)
            {
                return JsonResponse(HttpStatusCode.OK, new SessionClearResult("user-helper", "user-alice", ChannelKind.App, 3, DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var response = await client.DeleteAsync("/api/sessions/user-helper/messages?userId=ignored&channel=App");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var clearResult = await response.Content.ReadFromJsonAsync<SessionClearResult>(JsonOptions);
        Assert.NotNull(clearResult);
        Assert.Equal("user-alice", clearResult!.UserId);
        Assert.Equal(ChannelKind.App, clearResult.Channel);
        Assert.Contains(httpFactory.Requests, x =>
            x.Path == "/api/sessions/user-helper/messages"
            && x.Query.Contains("userId=user-alice", StringComparison.Ordinal)
            && x.Query.Contains("channel=App", StringComparison.Ordinal)
            && x.Method == HttpMethod.Delete);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UserJwt_RuntimeInfo_UsesOwnUserId_WhenProxying()
    {
        var root = CreateAgentsRoot();
        var observedAt = DateTimeOffset.UtcNow;
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings")
            {
                if (request.RequestUri.AbsolutePath == "/api/settings/agents/user-helper" && request.RequestUri.Query.Contains("forUserId=user-alice", StringComparison.Ordinal))
                {
                    return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                        "user-helper",
                        "User Helper",
                        "Shared",
                        LlmProviderKind.OpenAI,
                        "gpt-5.4-mini", DateTimeOffset.UtcNow));
                }
            }

            if (request.RequestUri?.AbsolutePath == "/api/sessions/user-helper/runtime-info")
            {
                return JsonResponse(HttpStatusCode.OK, new SessionRuntimeInfo(
                    AgentId: "user-helper",
                    UserId: "user-alice",
                    Channel: ChannelKind.App,
                    RunId: "run-1",
                    Provider: "OpenAI",
                    Model: "gpt-5.4-mini",
                    InputTokens: 100,
                    OutputTokens: 25,
                    TotalTokens: 125,
                    ObservedAt: observedAt));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alice", UserRole.User));

        var response = await client.GetAsync("/api/sessions/user-helper/runtime-info?userId=ignored&channel=App");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var runtimeInfo = await response.Content.ReadFromJsonAsync<SessionRuntimeInfo>(JsonOptions);
        Assert.NotNull(runtimeInfo);
        Assert.Equal("user-alice", runtimeInfo!.UserId);
        Assert.Equal(ChannelKind.App, runtimeInfo.Channel);
        Assert.Contains(httpFactory.Requests, x =>
            x.Path == "/api/sessions/user-helper/runtime-info"
            && x.Query.Contains("userId=user-alice", StringComparison.Ordinal)
            && x.Query.Contains("channel=App", StringComparison.Ordinal)
            && x.Method == HttpMethod.Get);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramWebhook_ReturnsBadRequest_ForSettingsBackedAgent()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/channels/telegram/webhook/jarvis")
        {
            Content = JsonContent.Create(new
            {
                update_id = 1,
                message = new
                {
                    message_id = 42,
                    text = "hello from settings",
                    chat = new { id = 123456789L }
                }
            }, options: JsonOptions)
        };
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/route");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramInbound_NewCommand_ClearsSessionAndQueuesConfirmation()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            if (request.Method == HttpMethod.Delete && request.RequestUri?.AbsolutePath == "/api/sessions/jarvis/messages")
            {
                return JsonResponse(HttpStatusCode.OK, new SessionClearResult("jarvis", "123456789", ChannelKind.Telegram, 4, DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.Host == "api.telegram.org")
            {
                return JsonResponse(HttpStatusCode.OK, new { ok = true });
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(
            root,
            httpFactory,
            settingsBaseUrl: "http://openparrot-settings",
            extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Security:ClientUserId"] = "123456789"
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var response = await client.PostAsJsonAsync("/api/channels/telegram/inbound", new TelegramInboundMessage(
            AgentId: "jarvis",
            ChatId: 123456789,
            MessageId: 42,
            Text: "/new",
            Username: null), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(httpFactory.Requests, x =>
            x.Path == "/api/sessions/jarvis/messages"
            && x.Query.Contains("userId=123456789", StringComparison.Ordinal)
            && x.Query.Contains("channel=Telegram", StringComparison.Ordinal)
            && x.Method == HttpMethod.Delete);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/route");
        await WaitUntilAsync(() => httpFactory.Requests.Any(x => x.Path == "/api/egress/channels/telegram/send"), TimeSpan.FromSeconds(3));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramInbound_StartsTypingBeforeRouting()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            if (request.RequestUri?.AbsolutePath == "/api/route")
            {
                return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest("req-1", "jarvis", "jarvis", DateTimeOffset.UtcNow));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(
            root,
            httpFactory,
            settingsBaseUrl: "http://openparrot-settings",
            extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Security:ClientUserId"] = "123456789"
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var response = await client.PostAsJsonAsync("/api/channels/telegram/inbound", new TelegramInboundMessage(
            AgentId: "jarvis",
            ChatId: 123456789,
            MessageId: 42,
            Text: "hello from telegram",
            Username: null), JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await WaitUntilAsync(() => httpFactory.Requests.Any(x => x.Path == "/api/egress/channels/telegram/action"), TimeSpan.FromSeconds(3));
        var routeCall = Assert.Single(httpFactory.Requests, x => x.Path == "/api/route");
        Assert.Contains("\"correlationId\":", routeCall.Body!, StringComparison.Ordinal);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramInbound_ReturnsTooManyRequests_WhenChatLimitIsExceeded()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            if (request.RequestUri?.AbsolutePath == "/api/route")
            {
                return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest("req-telegram", "jarvis", "jarvis", DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.Host == "api.telegram.org")
            {
                return JsonResponse(HttpStatusCode.OK, new { ok = true });
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:Security:ClientUserId"] = "123456789",
            [$"OpenParrot:Connect:IngressRateLimits:Policies:{ConnectIngressRateLimitPolicies.TelegramInboundChat}:BurstLimit"] = "1",
            [$"OpenParrot:Connect:IngressRateLimits:Policies:{ConnectIngressRateLimitPolicies.TelegramInboundChat}:BurstWindowSeconds"] = "60",
            [$"OpenParrot:Connect:IngressRateLimits:Policies:{ConnectIngressRateLimitPolicies.TelegramInboundChat}:SustainedLimit"] = "5",
            [$"OpenParrot:Connect:IngressRateLimits:Policies:{ConnectIngressRateLimitPolicies.TelegramInboundChat}:SustainedWindowSeconds"] = "300"
        };

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings", extraSettings: settings);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var firstResponse = await client.PostAsJsonAsync("/api/channels/telegram/inbound", new TelegramInboundMessage(
            AgentId: "jarvis",
            ChatId: 123456789L,
            MessageId: 1,
            Text: "hello from telegram",
            Username: null), JsonOptions);
        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);

        var secondResponse = await client.PostAsJsonAsync("/api/channels/telegram/inbound", new TelegramInboundMessage(
            AgentId: "jarvis",
            ChatId: 123456789L,
            MessageId: 2,
            Text: "hello again",
            Username: null), JsonOptions);

        Assert.Equal(HttpStatusCode.TooManyRequests, secondResponse.StatusCode);
        Assert.NotNull(secondResponse.Headers.RetryAfter);
        Assert.Equal("TelegramInboundChat", Assert.Single(secondResponse.Headers.GetValues("X-OpenParrot-RateLimit-Policy")));
        Assert.Equal(1, httpFactory.Requests.Count(x => x.Path == "/api/route"));
        Assert.Contains(httpFactory.Requests, x => x.Path == "/api/audit/events" && x.Body?.Contains("TelegramInboundRateLimited", StringComparison.Ordinal) == true);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramWebhook_ReturnsBadRequest_ForPhotoPayload()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/channels/telegram/webhook/jarvis")
        {
            Content = JsonContent.Create(new
            {
                update_id = 2,
                message = new
                {
                    message_id = 99,
                    caption = "describe photo",
                    photo = new[]
                    {
                        new { file_id = "photo-1", width = 640, height = 480, file_size = 11 }
                    },
                    chat = new { id = 123456789L }
                }
            }, options: JsonOptions)
        };
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path == "/api/route");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramOutbound_ReturnsBadRequest_ForChatOutsideAgentBinding()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsJsonAsync("/api/channels/telegram/outbound", new TelegramOutboundMessage(
            AgentId: "jarvis",
            ChatId: 999999L,
            Text: "blocked",
            ParseMode: "Markdown"), JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path.Contains("api.telegram.org", StringComparison.Ordinal));

        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("telegram")]
    [InlineData("email")]
    public async Task SaturatedOutboundQueue_Returns503BeforeAdmission(string channel)
    {
        var root = CreateAgentsRoot();
        var http = new RecordingHttpClientFactory(request =>
            request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/hacka/channels/telegram"
                ? JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("hacka", "fixture-token", [987654321], "MarkdownV2"))
                : JsonResponse(HttpStatusCode.OK, new { ok = true }));
        await using var factory = new ConnectApiFactory(root, http, settingsBaseUrl: "http://openparrot-settings",
            extraSettings: new Dictionary<string, string?> { ["OpenParrot:Connect:Delivery:QueueCapacity"] = "1" }, deliveryWorkers: false);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        object message = channel == "telegram" ? new TelegramOutboundMessage("hacka", 987654321, "queued", null)
            : new EmailOutboundMessage("hacka", "account", ["fixture@example.invalid"], null, "subject", "body");
        using var accepted = await client.PostAsJsonAsync($"/api/channels/{channel}/outbound", message, JsonOptions);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using var rejected = await client.PostAsJsonAsync($"/api/channels/{channel}/outbound", message, JsonOptions);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), rejected.Headers.RetryAfter!.Delta);
        using var problem = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal("delivery_queue_full", problem.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain(http.Requests, x => x.Path.StartsWith("/api/egress/channels/", StringComparison.Ordinal));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramOutbound_AcceptsQueuedDelivery_ForConfiguredAgent()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "hacka",
            DisplayName: "Hacka",
            Description: "sec",
            Provider: LlmProviderKind.Claude,
            Model: "claude-3-5-sonnet-latest",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/hacka/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("hacka", "hacka-token", [987654321], "MarkdownV2"));
            }

            if (request.RequestUri?.Host == "api.telegram.org")
            {
                return JsonResponse(HttpStatusCode.OK, new { ok = true });
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsJsonAsync("/api/channels/telegram/outbound", new TelegramOutboundMessage(
            AgentId: "hacka",
            ChatId: 987654321L,
            Text: "queued",
            ParseMode: "MarkdownV2"), JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<TelegramDeliveryResponse>(JsonOptions);
        Assert.NotNull(payload);
        Assert.True(payload!.Success);

        await WaitUntilAsync(() => httpFactory.Requests.Any(x => x.Path == "/api/egress/channels/telegram/send"), TimeSpan.FromSeconds(3));
        Assert.Contains(httpFactory.Requests, x => x.Path == "/api/egress/channels/telegram/send" && x.ClientName == OpenParrotSecurity.InternalClientName);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramOutbound_AcceptsQueuedDelivery_ForDirectChannel()
    {
        var root = CreateAgentsRoot();

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/channels/telegram/creator-telegram")
            {
                return JsonResponse(HttpStatusCode.OK, new TelegramChannelRuntimeRecord(
                    ChannelId: "creator-telegram",
                    Enabled: true,
                    BotToken: "creator-token",
                    ParseMode: "MarkdownV2",
                    UpdatedAt: DateTimeOffset.UtcNow,
                    AllowedUsers: [new TelegramChannelAllowedUserRecord("987654321", 987654321, DateTimeOffset.UtcNow)]));
            }

            if (request.RequestUri?.Host == "api.telegram.org")
            {
                return JsonResponse(HttpStatusCode.OK, new { ok = true });
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsJsonAsync("/api/channels/telegram/outbound", new TelegramOutboundMessage(
            AgentId: "jarvis",
            ChatId: 987654321L,
            Text: "queued",
            ParseMode: "MarkdownV2",
            ChannelId: "creator-telegram"), JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        await WaitUntilAsync(() => httpFactory.Requests.Any(x => x.Path == "/api/egress/channels/telegram/send"), TimeSpan.FromSeconds(3));
        Assert.Contains(httpFactory.Requests, x => x.Path == "/api/settings/channels/telegram/creator-telegram");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramOutbound_FailedDelivery_AuditDoesNotStoreRawTelegramBody()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        const string leakedFragment = "token-should-not-appear";
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            if (request.RequestUri?.AbsolutePath == "/api/egress/channels/telegram/send")
            {
                return JsonResponse(HttpStatusCode.OK,
                    new EgressTelegramSendResult(false, 0, 0, null, "telegram_rejected", $"redacted {leakedFragment}"));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsJsonAsync("/api/channels/telegram/outbound", new TelegramOutboundMessage(
            AgentId: "jarvis",
            ChatId: 123456789L,
            Text: "queued",
            ParseMode: "Markdown"), JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        await WaitUntilAsync(
            () => httpFactory.Requests.Any(x => x.Path == "/api/audit/events" && x.Body?.Contains("TelegramOutboundDelivery", StringComparison.Ordinal) == true && x.Body.Contains("telegramErrorCode", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(3));

        var auditRequest = httpFactory.Requests.Last(x => x.Path == "/api/audit/events" && x.Body?.Contains("TelegramOutboundDelivery", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(leakedFragment, auditRequest.Body, StringComparison.Ordinal);
        Assert.Contains("telegramErrorCode", auditRequest.Body, StringComparison.Ordinal);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramOutbound_DelegatesParseModeFallbackToEgressBroker()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var telegramRequestCount = 0;
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            if (request.RequestUri?.AbsolutePath == "/api/egress/channels/telegram/send")
            {
                telegramRequestCount++;
                return JsonResponse(HttpStatusCode.OK, new EgressTelegramSendResult(true, 1, 1, 1234));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsJsonAsync("/api/channels/telegram/outbound", new TelegramOutboundMessage(
            AgentId: "jarvis",
            ChatId: 123456789L,
            Text: "Tool execution failed for 'custom_mitre-attck-training': Tool is not registered or not allowed for the agent.",
            ParseMode: "Markdown"), JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await WaitUntilAsync(() => telegramRequestCount >= 1, TimeSpan.FromSeconds(3));
        Assert.Equal(1, telegramRequestCount);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramChatAction_StartsTyping_ForConfiguredAgent()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            if (request.RequestUri?.Host == "api.telegram.org")
            {
                return JsonResponse(HttpStatusCode.OK, new { ok = true });
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsJsonAsync("/api/channels/telegram/chat-actions", new TelegramChatActionRequest(
            OperationId: "run-123",
            AgentId: "jarvis",
            ChatId: 123456789L,
            Action: "typing",
            Enabled: true,
            MaxDurationSeconds: 1), JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await WaitUntilAsync(() => httpFactory.Requests.Any(x => x.Path == "/api/egress/channels/telegram/action"), TimeSpan.FromSeconds(3));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TelegramChatAction_ReturnsBadRequest_ForChatOutsideAgentBinding()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram")
            {
                return JsonResponse(HttpStatusCode.OK, CreateTelegramBinding("jarvis", "jarvis-token", [123456789], "Markdown"));
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsJsonAsync("/api/channels/telegram/chat-actions", new TelegramChatActionRequest(
            OperationId: "run-456",
            AgentId: "jarvis",
            ChatId: 999999L,
            Action: "typing",
            Enabled: true,
            MaxDurationSeconds: 1), JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, x => x.Path.Contains("/sendChatAction", StringComparison.Ordinal));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UpsertAgent_RequiresSettingsService()
    {
        var root = CreateAgentsRoot();
        var skillsRoot = Path.Combine(root, "skills");
        Directory.CreateDirectory(skillsRoot);

        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { ok = true }));

        await using var factory = new ConnectApiFactory(root, httpFactory, skillsRoot);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PutAsJsonAsync("/api/agents/jarvis", new AgentConfigurationUpsert(
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini")
        {
            SkillAllowlist = ["slack"]
        }, JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertProblemCodeAsync(response, "settings_service_required");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UpsertAgent_ReturnsStructuredBadRequest_ForSettingsValidation()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis")
            {
                return JsonResponse(HttpStatusCode.BadRequest, new { error = "Settings validation failed for agent skill approvals." });
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PutAsJsonAsync("/api/agents/jarvis", new AgentConfigurationUpsert(
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini")
        {
            SkillAllowlist = ["briefing"]
        }, JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertProblemCodeAsync(response, "settings_validation_failed");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UploadAgentAvatar_ProxiesToSettingsService()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis"
                && string.IsNullOrEmpty(request.RequestUri.Query))
            {
                return JsonResponse(HttpStatusCode.OK, CreateAvatarAgent("user-alpha"));
            }
            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis/avatar")
            {
                return JsonResponse(HttpStatusCode.OK, CreateAvatarAgent("user-alpha") with
                {
                    AvatarUpdatedAt = DateTimeOffset.UtcNow
                });
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alpha", UserRole.User));

        using var upload = new MultipartFormDataContent();
        using var avatarContent = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGNgAAAAAgABSK+kcQAAAABJRU5ErkJggg=="));
        avatarContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        upload.Add(avatarContent, "avatar", "jarvis.png");
        upload.Add(new StringContent("0"), "cropX");
        upload.Add(new StringContent("0"), "cropY");
        upload.Add(new StringContent("1"), "cropSize");

        var response = await client.PutAsync("/api/agents/jarvis/avatar", upload);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(httpFactory.Requests, x => x.Path == "/api/settings/agents/jarvis/avatar" && x.Host == "openparrot-settings" && x.Method == HttpMethod.Put);

        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task AgentAvatar_RejectsAnonymousRequestsWithoutCallingSettings(string method)
    {
        var root = CreateAgentsRoot();
        var httpFactory = CreateAvatarHttpFactory();
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/api/agents/jarvis/avatar"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(httpFactory.Requests);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AgentAvatar_RejectsClientPrincipalWithoutForwardingAvatar()
    {
        var root = CreateAgentsRoot();
        var httpFactory = CreateAvatarHttpFactory();
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var response = await client.GetAsync("/api/agents/jarvis/avatar");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Path.EndsWith("/avatar", StringComparison.Ordinal));
        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task AgentAvatar_RejectsNonOwnerMutationWithoutForwardingAvatar(string method)
    {
        var root = CreateAgentsRoot();
        var httpFactory = CreateAvatarHttpFactory();
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-other", UserRole.User));

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/api/agents/jarvis/avatar"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Path.EndsWith("/avatar", StringComparison.Ordinal));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AgentAvatar_AllowsAssignedReaderButNotMutation()
    {
        var root = CreateAgentsRoot();
        var httpFactory = CreateAvatarHttpFactory();
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-assigned", UserRole.User));

        var getResponse = await client.GetAsync("/api/agents/jarvis/avatar");
        var deleteResponse = await client.DeleteAsync("/api/agents/jarvis/avatar");

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal("image/png", getResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.Forbidden, deleteResponse.StatusCode);
        Assert.Single(httpFactory.Requests, request => request.Path.EndsWith("/avatar", StringComparison.Ordinal));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AgentAvatar_AllowsAdministratorMutation()
    {
        var root = CreateAgentsRoot();
        var httpFactory = CreateAvatarHttpFactory();
        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("admin-user", UserRole.Admin));

        var response = await client.DeleteAsync("/api/agents/jarvis/avatar");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(httpFactory.Requests, request => request.Path == "/api/settings/agents/jarvis/avatar" && request.Method == HttpMethod.Delete);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetOwnAvatar_ProxiesToIdentityService()
    {
        var root = CreateAgentsRoot();
        var avatarBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGNgAAAAAgABSK+kcQAAAABJRU5ErkJggg==");
        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-identity" && request.RequestUri.AbsolutePath.EndsWith("/avatar", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(avatarBytes)
                    {
                        Headers = { ContentType = new MediaTypeHeaderValue("image/png") }
                    }
                };
            }

            return JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
        });

        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:IdentityBaseUrl"] = "http://openparrot-identity"
        };

        await using var factory = new ConnectApiFactory(root, httpFactory, extraSettings: settings);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alpha", UserRole.User));

        var response = await client.GetAsync("/api/users/me/avatar");

        Assert.NotEmpty(httpFactory.Requests);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(avatarBytes, await response.Content.ReadAsByteArrayAsync());
        var upstreamRequest = Assert.Single(httpFactory.Requests, request => request.Host == "openparrot-identity" && request.Method == HttpMethod.Get);
        Assert.Equal("/api/identity/users/user-alpha/avatar", upstreamRequest.Path);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UpsertAgent_RejectsBlankDescription_WithoutForwardingToSettings()
    {
        var root = CreateAgentsRoot();
        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { ok = true }));

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PutAsJsonAsync("/api/agents/jarvis", new AgentConfigurationUpsert(
            DisplayName: "Jarvis",
            Description: "  \t",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertProblemCodeAsync(response, "agent_validation_failed");
        Assert.DoesNotContain(httpFactory.Requests, request => request.Path == "/api/settings/agents/jarvis");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetAndUpsertAgentMemory_RequiresSettingsService()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));
        // Memory is now per-(user, agent); seed the user-scoped path under agents/{agentId}/users/{userId}/MEMORY.md.
        var userMemoryDir = Path.Combine(root, "jarvis", "users", "u1");
        Directory.CreateDirectory(userMemoryDir);
        File.WriteAllText(Path.Combine(userMemoryDir, "MEMORY.md"), "# Memory\n\nExisting note");

        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { ok = true }));

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var getResponse = await client.GetAsync("/api/agents/jarvis/memory?userId=u1");
        Assert.Equal(HttpStatusCode.BadRequest, getResponse.StatusCode);
        await AssertProblemCodeAsync(getResponse, "settings_service_required");

        var putResponse = await client.PutAsJsonAsync("/api/agents/jarvis/memory?userId=u1", new AgentMemoryUpsert("Daily note", "append"), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, putResponse.StatusCode);
        await AssertProblemCodeAsync(putResponse, "settings_service_required");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UserVaultProfile_ForwardsToSettings_ForAuthenticatedUser()
    {
        var root = CreateAgentsRoot();
        var now = DateTimeOffset.UtcNow;
        var currentProfile = new UserVaultProfile(
            UserId: "user-alpha",
            WorkspaceId: "11111111-1111-4111-8111-111111111111",
            DisplayName: "Personal Vault",
            IsRuntimePersonalVault: true,
            Enabled: true,
            AccessMode: "readOnly",
            InstructionsMarkdown: "Use Inbox for captures.",
            DefaultInboxFolder: "Inbox",
            TemplatesFolder: "Templates",
            AllowedWriteFolders: ["Inbox"],
            DeniedFolders: ["Private"],
            LinkStyle: "wikilink",
            ConflictPolicy: "append",
            UpdatedAt: now);

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings" && request.RequestUri.AbsolutePath == "/api/settings/users/user-alpha/vault")
            {
                if (request.Method == HttpMethod.Get)
                {
                    return JsonResponse(HttpStatusCode.OK, currentProfile);
                }

                if (request.Method == HttpMethod.Delete)
                {
                    return JsonResponse(HttpStatusCode.NoContent, new { ok = true });
                }
            }

            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/users/user-alpha/vault/preferences"
                && request.Method == HttpMethod.Put)
            {
                var upsert = JsonSerializer.Deserialize<PersonalVaultPreferences>(
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult(),
                    JsonOptions)!;
                currentProfile = currentProfile with
                {
                    InstructionsMarkdown = upsert.InstructionsMarkdown ?? string.Empty,
                    UpdatedAt = now.AddMinutes(5)
                };
                return JsonResponse(HttpStatusCode.OK, currentProfile);
            }

            return JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alpha", UserRole.Admin));

        var getResponse = await client.GetAsync("/api/users/me/vault");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var getPayload = await getResponse.Content.ReadFromJsonAsync<UserVaultProfile>(JsonOptions);
        Assert.Equal("11111111-1111-4111-8111-111111111111", getPayload!.WorkspaceId);

        var putResponse = await client.PutAsJsonAsync("/api/users/me/vault/preferences", new PersonalVaultPreferences(
            InstructionsMarkdown: "Append dated sections."), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        var putPayload = await putResponse.Content.ReadFromJsonAsync<UserVaultProfile>(JsonOptions);
        Assert.Equal("readOnly", putPayload!.AccessMode);
        Assert.Equal(currentProfile.WorkspaceId, putPayload.WorkspaceId);

        var deleteResponse = await client.DeleteAsync("/api/users/me/vault");
        Assert.Equal(HttpStatusCode.Conflict, deleteResponse.StatusCode);

        Assert.Contains(httpFactory.Requests, request => request.Host == "openparrot-settings" && request.Path == "/api/settings/users/user-alpha/vault" && request.Method == HttpMethod.Get);
        Assert.Contains(httpFactory.Requests, request => request.Host == "openparrot-settings" && request.Path == "/api/settings/users/user-alpha/vault/preferences" && request.Method == HttpMethod.Put);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Host == "openparrot-settings" && request.Path == "/api/settings/users/user-alpha/vault" && request.Method == HttpMethod.Put);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Method == HttpMethod.Delete);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UserVaultProbe_ForwardsToRoute_ForAuthenticatedUser()
    {
        var root = CreateAgentsRoot();

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.Host == "openparrot-settings"
                && request.RequestUri.AbsolutePath == "/api/settings/users/user-alpha/vault"
                && request.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, new UserVaultProfile(
                    UserId: "user-alpha",
                    WorkspaceId: "11111111-1111-4111-8111-111111111111",
                    DisplayName: "Personal Vault",
                    IsRuntimePersonalVault: true,
                    Enabled: true,
                    AccessMode: "readWrite",
                    InstructionsMarkdown: string.Empty,
                    DefaultInboxFolder: null,
                    TemplatesFolder: null,
                    AllowedWriteFolders: [],
                    DeniedFolders: [],
                    LinkStyle: "wikilink",
                    ConflictPolicy: "append",
                    UpdatedAt: DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.Host == "openparrot-workspace" && request.RequestUri.AbsolutePath == "/api/workspace/users/user-alpha/workspaces/11111111-1111-4111-8111-111111111111/probe")
            {
                return JsonResponse(HttpStatusCode.OK, new UserVaultProbeResult(
                    Reachable: true,
                    Exists: true,
                    IsDirectory: true,
                    Error: null));
            }

            return JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("user-alpha", UserRole.Admin));

        var response = await client.PostAsJsonAsync("/api/users/me/vault/probe", new UserVaultProbeRequest("11111111-1111-4111-8111-111111111111"), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<UserVaultProbeResult>(JsonOptions);
        Assert.NotNull(payload);
        Assert.True(payload!.Reachable);
        Assert.Contains(httpFactory.Requests, request =>
            request.Host == "openparrot-workspace"
            && request.Path.EndsWith("/probe", StringComparison.Ordinal)
            && request.Method == HttpMethod.Get);

        var rejected = await client.PostAsJsonAsync(
            "/api/users/me/vault/probe",
            new UserVaultProbeRequest("22222222-2222-4222-8222-222222222222"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, request => request.Host == "openparrot-route");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UpsertAgentJobs_RequiresSettingsService()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { ok = true }));

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PutAsJsonAsync("/api/agents/jarvis/jobs", new AgentJobsStructuredUpsert([
            new AgentJobDocumentEntry(
                JobId: "daily-briefing",
                Name: "Daily Briefing",
                Description: "Invalid cron.",
                Schedule: "invalid cron",
                Message: "Gib mir ein Morning Briefing",
                Enabled: true)
        ]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertProblemCodeAsync(response, "settings_service_required");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetAndUpsertAgentJobs_RequiresSettingsService()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));
        File.WriteAllText(Path.Combine(root, "jarvis", "JOBS.md"), "---\njobs:\n  - id: daily-briefing\n    name: Daily Briefing\n    description: Send the morning briefing.\n    schedule: \"0 6 * * *\"\n    message: \"Gib mir ein Morning Briefing\"\n    enabled: true\n---");

        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { ok = true }));

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var getResponse = await client.GetAsync("/api/agents/jarvis/jobs");
        Assert.Equal(HttpStatusCode.BadRequest, getResponse.StatusCode);
        await AssertProblemCodeAsync(getResponse, "settings_service_required");

        var putResponse = await client.PutAsJsonAsync("/api/agents/jarvis/jobs", new AgentJobsStructuredUpsert([
            new AgentJobDocumentEntry(
                JobId: "daily-briefing",
                Name: "Daily Briefing",
                Description: "Send the morning briefing.",
                Schedule: "0 7 * * *",
                Message: "Gib mir ein Morning Briefing",
                Enabled: false,
                TimeZone: "Europe/Berlin")
        ]), JsonOptions);
            Assert.Equal(HttpStatusCode.BadRequest, putResponse.StatusCode);
            await AssertProblemCodeAsync(putResponse, "settings_service_required");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetAgentJobs_RequiresSettingsService()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));
        File.WriteAllText(Path.Combine(root, "jarvis", "JOBS.md"), "---\njobs:\n  - id: daily-briefing\n    name: Daily Briefing\n    description: Invalid cron.\n    schedule: \"invalid cron\"\n    message: \"Gib mir ein Morning Briefing\"\n    enabled: true\n---");

        var httpFactory = new RecordingHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new { ok = true }));

        await using var factory = new ConnectApiFactory(root, httpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/agents/jarvis/jobs");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertProblemCodeAsync(response, "settings_service_required");

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetAgentJobs_ReturnsEmptyJobsDocument_WhenAgentHasNoJobs()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    AgentId: "jarvis",
                    DisplayName: "Jarvis",
                    Description: "ops",
                    Provider: LlmProviderKind.OpenAI,
                    Model: "gpt-4o-mini",
                    UpdatedAt: DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/jobs" && request.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, Array.Empty<SettingsJobRecord>());
            }

            return JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/agents/jarvis/jobs");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var jobs = await response.Content.ReadFromJsonAsync<AgentJobsStructuredDocument>(JsonOptions);
        Assert.NotNull(jobs);
        Assert.Equal("jarvis", jobs!.AgentId);
        Assert.Empty(jobs.Jobs);
        Assert.Contains(httpFactory.Requests, request =>
            request.Path == "/api/settings/jobs" && request.Query.Contains("agentId=jarvis", StringComparison.Ordinal));

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PerJobAgentJob_Routes_ThroughSettings()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var saved = new SettingsJobRecord(
            AgentId: "jarvis",
            JobId: "daily-briefing",
            Name: "Daily Briefing",
            Description: "Morning briefing",
            Schedule: "0 7 * * *",
            Message: "Gib mir ein Morning Briefing",
            Enabled: true,
            TimeZone: "Europe/Berlin",
            UpdatedAt: DateTimeOffset.UtcNow,
            CreatorUserId: "admin-user",
            ExecutionMode: JobExecutionMode.Message,
            DelegationTemplateId: null);

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    AgentId: "jarvis",
                    DisplayName: "Jarvis",
                    Description: "ops",
                    Provider: LlmProviderKind.OpenAI,
                    Model: "gpt-4o-mini",
                    UpdatedAt: DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/jobs/jarvis/daily-briefing" && request.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, saved);
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/jobs/jarvis/daily-briefing" && request.Method == HttpMethod.Put)
            {
                return JsonResponse(HttpStatusCode.OK, saved);
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/jobs/jarvis/daily-briefing" && request.Method == HttpMethod.Delete)
            {
                return JsonResponse(HttpStatusCode.NoContent, new { });
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/jobs/jarvis/missing-job" && request.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var getResponse = await client.GetAsync("/api/agents/jarvis/jobs/daily-briefing");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var fetched = await getResponse.Content.ReadFromJsonAsync<AgentJobDocumentEntry>(JsonOptions);
        Assert.NotNull(fetched);
        Assert.Equal("daily-briefing", fetched!.JobId);
        Assert.Equal("admin-user", fetched.CreatorUserId);

        var putResponse = await client.PutAsJsonAsync(
            "/api/agents/jarvis/jobs/daily-briefing",
            new AgentJobDocumentEntry(
                JobId: "daily-briefing",
                Name: "Daily Briefing",
                Description: "Morning briefing",
                Schedule: "0 7 * * *",
                Message: "Gib mir ein Morning Briefing",
                Enabled: true,
                TimeZone: "Europe/Berlin",
                CreatorUserId: "admin-user",
                ExecutionMode: JobExecutionMode.Message,
                DelegationTemplateId: null),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        var upserted = await putResponse.Content.ReadFromJsonAsync<AgentJobDocumentEntry>(JsonOptions);
        Assert.NotNull(upserted);
        Assert.Equal("daily-briefing", upserted!.JobId);

        var deleteResponse = await client.DeleteAsync("/api/agents/jarvis/jobs/daily-briefing");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var missingResponse = await client.GetAsync("/api/agents/jarvis/jobs/missing-job");
        Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);

        Assert.Contains(httpFactory.Requests, request =>
            request.Path == "/api/settings/jobs/jarvis/daily-briefing" && request.Method == HttpMethod.Get);
        Assert.Contains(httpFactory.Requests, request =>
            request.Path == "/api/settings/jobs/jarvis/daily-briefing" && request.Method == HttpMethod.Put);
        Assert.Contains(httpFactory.Requests, request =>
            request.Path == "/api/settings/jobs/jarvis/daily-briefing" && request.Method == HttpMethod.Delete);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task UpsertAgentJobs_ListDoesNotDeleteMissing()
    {
        var root = CreateAgentsRoot();
        WriteAgent(root, new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "ops",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow));

        var existingJob = new SettingsJobRecord(
            AgentId: "jarvis",
            JobId: "morning-briefing",
            Name: "Morning Briefing",
            Description: "Daily morning",
            Schedule: "0 6 * * *",
            Message: "Briefing",
            Enabled: true,
            TimeZone: null,
            UpdatedAt: DateTimeOffset.UtcNow,
            CreatorUserId: "admin-user");

        var newJob = new SettingsJobRecord(
            AgentId: "jarvis",
            JobId: "evening-briefing",
            Name: "Evening Briefing",
            Description: "Daily evening",
            Schedule: "0 18 * * *",
            Message: "Briefing",
            Enabled: true,
            TimeZone: null,
            UpdatedAt: DateTimeOffset.UtcNow,
            CreatorUserId: "admin-user");

        var httpFactory = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentConfiguration(
                    AgentId: "jarvis",
                    DisplayName: "Jarvis",
                    Description: "ops",
                    Provider: LlmProviderKind.OpenAI,
                    Model: "gpt-4o-mini",
                    UpdatedAt: DateTimeOffset.UtcNow));
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/jobs" && request.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, new[] { existingJob });
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/jobs/jarvis/evening-briefing" && request.Method == HttpMethod.Put)
            {
                return JsonResponse(HttpStatusCode.OK, newJob);
            }

            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        await using var factory = new ConnectApiFactory(root, httpFactory, settingsBaseUrl: "http://openparrot-settings");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var putResponse = await client.PutAsJsonAsync("/api/agents/jarvis/jobs", new AgentJobsStructuredUpsert([
            new AgentJobDocumentEntry(
                JobId: "evening-briefing",
                Name: "Evening Briefing",
                Description: "Daily evening",
                Schedule: "0 18 * * *",
                Message: "Briefing",
                Enabled: true)
        ]), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        Assert.DoesNotContain(httpFactory.Requests, request =>
            request.Method == HttpMethod.Delete);

        Directory.Delete(root, recursive: true);
    }

    private static string CreateAgentsRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-connect-agents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void WriteAgent(string root, AgentConfiguration agent)
    {
        var dir = Path.Combine(root, agent.AgentId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "agent.json"), JsonSerializer.Serialize(agent, JsonOptions));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("Condition not met within timeout.");
    }

    private static HttpResponseMessage JsonResponse<T>(HttpStatusCode statusCode, T payload)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
    }

    private static async Task AssertProblemCodeAsync(HttpResponseMessage response, string expectedCode)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(expectedCode, problem.GetProperty("code").GetString());
        Assert.Equal((int)response.StatusCode, problem.GetProperty("status").GetInt32());
        Assert.True(problem.TryGetProperty("traceId", out var traceId));
        Assert.False(string.IsNullOrWhiteSpace(traceId.GetString()));
    }

    private static AgentConfiguration CreateAvatarAgent(string ownerUserId) => new(
        AgentId: "jarvis",
        DisplayName: "Jarvis",
        Description: "ops",
        Provider: LlmProviderKind.OpenAI,
        Model: "gpt-4o-mini",
        UpdatedAt: DateTimeOffset.UtcNow)
    {
        OwnerUserId = ownerUserId
    };

    private static RecordingHttpClientFactory CreateAvatarHttpFactory()
    {
        var avatarBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGNgAAAAAgABSK+kcQAAAABJRU5ErkJggg==");
        return new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis")
            {
                return request.RequestUri.Query.Contains("forUserId=user-assigned", StringComparison.Ordinal)
                    || string.IsNullOrEmpty(request.RequestUri.Query)
                        ? JsonResponse(HttpStatusCode.OK, CreateAvatarAgent("user-owner"))
                        : JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis/avatar")
            {
                if (request.Method == HttpMethod.Get)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(avatarBytes)
                        {
                            Headers = { ContentType = new MediaTypeHeaderValue("image/png") }
                        }
                    };
                }

                return request.Method == HttpMethod.Delete
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : JsonResponse(HttpStatusCode.OK, CreateAvatarAgent("user-owner"));
            }

            return JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
        });
    }

    private static TelegramAgentRuntimeBindingRecord CreateTelegramBinding(string agentId, string botToken, IReadOnlyList<long> allowedChatIds, string parseMode)
    {
        return new TelegramAgentRuntimeBindingRecord(
            AgentId: agentId,
            ChannelId: $"{agentId}-telegram",
            Enabled: true,
            BotToken: botToken,
            PollingEnabled: false,
            ParseMode: parseMode,
                UpdatedAt: DateTimeOffset.UtcNow,
                AllowedUsers: allowedChatIds.Select(chatId => new TelegramChannelAllowedUserRecord(chatId.ToString(), chatId, DateTimeOffset.UtcNow)).ToArray());
    }

    private sealed class ConnectApiFactory(string agentsRoot, IHttpClientFactory httpClientFactory, string? skillsRoot = null, string? settingsBaseUrl = null, IReadOnlyDictionary<string, string?>? extraSettings = null, bool deliveryWorkers = true) : WebApplicationFactory<OpenParrot.Connect.ConnectEntryPoint>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            if (!string.IsNullOrWhiteSpace(skillsRoot))
            {
                builder.UseSetting("OpenParrot:Skills:RootPath", skillsRoot);
            }
            builder.UseSetting("OpenParrot:RouteBaseUrl", "http://openparrot-route");
            builder.UseSetting("OpenParrot:SessionBaseUrl", "http://openparrot-session");
            builder.UseSetting("OpenParrot:EgressBaseUrl", "http://openparrot-egress");
            builder.UseSetting("OpenParrot:WorkspaceBaseUrl", "http://openparrot-workspace");
            if (!string.IsNullOrWhiteSpace(settingsBaseUrl))
            {
                builder.UseSetting("OpenParrot:SettingsBaseUrl", settingsBaseUrl);
            }
            builder.UseSetting("OpenParrot:Attachments:RootPath", Path.Combine(agentsRoot, "_attachments"));
            builder.UseSetting("OpenParrot:Limits:Storage:GlobalWriteReservePercent", "1");
            builder.UseSetting("OpenParrot:Limits:Storage:GlobalWriteReserveBytes", "1");
            builder.UseSetting("OpenParrot:Security:ClientApiKey", "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            builder.UseSetting("OpenParrot:Security:ClientApiKeyEnabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientUserId", "integration-user");
            builder.UseSetting("OpenParrot:Security:ClientAllowedAgentIds", "jarvis,agent-1,shared-helper,alice-agent,bob-agent,backoffice-helper");
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", JwtIssuer);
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
                OpenParrotSecurity.ScopeEmailOutbound,
                OpenParrotSecurity.ScopeAgentsRead,
                OpenParrotSecurity.ScopeAgentsWrite,
                OpenParrotSecurity.ScopeSettingsRead,
                OpenParrotSecurity.ScopeSettingsWrite));
            builder.ConfigureTestServices(services =>
            {
                TestAccessTokenLiveState.Add(services);
                services.RemoveAll<IUserLifecycleClient>();
                services.AddSingleton<IUserLifecycleClient>(new TestUserLifecycle());
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton(httpClientFactory);
                if (deliveryWorkers)
                {
                    services.AddHostedService(static sp => sp.GetRequiredService<TelegramDeliveryService>());
                    services.AddHostedService(static sp => sp.GetRequiredService<EmailDeliveryService>());
                }
            });
        }
    }

    private sealed class RecordingHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : IHttpClientFactory
    {
        public ConcurrentQueue<(string ClientName, string Path, string Query, string Host, HttpMethod Method, string? Body, IReadOnlyDictionary<string, string> Headers)> Requests { get; } = [];

        public HttpClient CreateClient(string name)
        {
            return new HttpClient(new RecordingHandler(this, responseFactory, name), disposeHandler: true);
        }

        private sealed class RecordingHandler(RecordingHttpClientFactory owner, Func<HttpRequestMessage, HttpResponseMessage> responseFactory, string clientName) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
                var headers = request.Headers
                    .ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase);
                if (request.Content is not null)
                {
                    foreach (var header in request.Content.Headers)
                    {
                        headers[header.Key] = string.Join(",", header.Value);
                    }
                }
                owner.Requests.Enqueue((clientName, request.RequestUri?.AbsolutePath ?? string.Empty, request.RequestUri?.Query ?? string.Empty, request.RequestUri?.Host ?? string.Empty, request.Method, body, headers));

                if (request.RequestUri?.AbsolutePath.EndsWith("/chat-sessions/resolve", StringComparison.Ordinal) == true)
                {
                    var candidate = responseFactory(request);
                    if (!candidate.IsSuccessStatusCode) return candidate;
                    var payload = await candidate.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("chatSessionId", out _)) return candidate;
                    candidate.Dispose();
                    var resolve = JsonSerializer.Deserialize<ChatSessionResolve>(body!, JsonOptions)!;
                    return JsonResponse(HttpStatusCode.OK, new { chatSessionId = resolve.ChatSessionId ?? "legacy-chat" });
                }

                if (request.RequestUri?.AbsolutePath == "/api/settings/agents" && string.IsNullOrEmpty(request.RequestUri.Query))
                {
                    return JsonResponse(HttpStatusCode.OK, Array.Empty<AgentConfigurationSummary>());
                }

                if (request.RequestUri?.AbsolutePath is { } path
                    && path.StartsWith("/api/settings/users/", StringComparison.Ordinal)
                    && path.EndsWith("/agents", StringComparison.Ordinal))
                {
                    var userId = Uri.UnescapeDataString(path["/api/settings/users/".Length..^"/agents".Length]);
                    return JsonResponse(HttpStatusCode.OK, new UserAgentAssignmentsRecord(userId, ["jarvis", "hacka"], DateTimeOffset.UtcNow));
                }

                if (request.RequestUri?.AbsolutePath == "/api/settings/channels/telegram")
                {
                    var now = DateTimeOffset.UtcNow;
                    return JsonResponse(HttpStatusCode.OK, new[]
                    {
                        new TelegramChannelSettingsRecord("jarvis-telegram", "Jarvis", true, true, "********", false, "Markdown", now,
                            "jarvis", "Jarvis", [new TelegramChannelAllowedUserRecord("123456789", 123456789, now)]),
                        new TelegramChannelSettingsRecord("hacka-telegram", "Hacka", true, true, "********", false, "MarkdownV2", now,
                            "hacka", "Hacka", [new TelegramChannelAllowedUserRecord("987654321", 987654321, now)]),
                        new TelegramChannelSettingsRecord("creator-telegram", "Creator", true, true, "********", false, "MarkdownV2", now,
                            "jarvis", "Jarvis", [new TelegramChannelAllowedUserRecord("987654321", 987654321, now)])
                    });
                }

                if (request.RequestUri?.AbsolutePath is { } egressPath
                    && egressPath.StartsWith("/api/egress/channels/telegram/", StringComparison.Ordinal))
                {
                    var candidate = responseFactory(request);
                    var candidateBody = candidate.Content is null
                        ? string.Empty
                        : await candidate.Content.ReadAsStringAsync(cancellationToken);
                    if (candidateBody.Contains("\"success\"", StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                    candidate.Dispose();
                    return egressPath switch
                    {
                        "/api/egress/channels/telegram/send" => JsonResponse(HttpStatusCode.OK,
                            new EgressTelegramSendResult(true, 1, 0, 1234)),
                        "/api/egress/channels/telegram/file" => JsonResponse(HttpStatusCode.OK,
                            new EgressTelegramFileResult(false, null, null, null, 0, "file_unavailable")),
                        _ => JsonResponse(HttpStatusCode.OK, new EgressTelegramOperationResult(true))
                    };
                }

                return responseFactory(request);
            }
        }
    }

    private sealed class ThrowingHttpClientFactory(HttpRequestException exception) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            return new HttpClient(new ThrowingHandler(exception), disposeHandler: true);
        }

        private sealed class ThrowingHandler(HttpRequestException exception) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromException<HttpResponseMessage>(exception);
        }
    }

    private sealed class ChunkedJsonContent(string json) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            await stream.WriteAsync(bytes);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
