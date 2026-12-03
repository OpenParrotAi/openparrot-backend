using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class SessionApiTests(PostgresFixture postgres)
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

    private static string IssueDelegatedSessionJwt(string userId, UserRole role)
        => TestJwt.IssueDelegatedToken(
            BuildJwtConfig(),
            userId,
            role,
            OpenParrotServicePrincipals.Connect,
            OpenParrotServicePrincipals.Session,
            [OpenParrotSecurity.ScopeSessionsRead],
            [$"user:{userId}"],
            "test-certificate-binding");

    [Fact]
    public async Task ProjectChats_LegacyDevelopmentBridgePreservesUserBoundaries()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("project-chats-legacy");
        await using var factory = new SessionApiFactory(databaseConnection);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SessionStore>();
        var alice = await store.CreateChatAsync("jarvis", "alice", CancellationToken.None);
        var bob = await store.CreateChatAsync("jarvis", "bob", CancellationToken.None);
        var projectId = Guid.NewGuid().ToString("N");

        using var assigned = await client.PutAsJsonAsync(
            $"/api/agents/jarvis/chat-sessions/{alice.ChatSessionId}/project?userId=alice", new ChatProjectWrite(projectId));
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        using var foreignWrite = await client.PutAsJsonAsync(
            $"/api/agents/jarvis/chat-sessions/{bob.ChatSessionId}/project?userId=alice", new ChatProjectWrite(projectId));
        Assert.Equal(HttpStatusCode.NotFound, foreignWrite.StatusCode);

        using var owned = await client.GetAsync($"/api/projects/chats/{alice.ChatSessionId}?userId=alice");
        Assert.Equal(HttpStatusCode.OK, owned.StatusCode);
        using var foreignRead = await client.GetAsync($"/api/projects/chats/{alice.ChatSessionId}?userId=bob");
        Assert.Equal(HttpStatusCode.NotFound, foreignRead.StatusCode);
        var chats = await client.GetFromJsonAsync<ChatSessionRecord[]>($"/api/projects/{projectId}/chats?userId=alice", JsonOptions);
        Assert.Equal(alice.ChatSessionId, Assert.Single(chats!).ChatSessionId);
        var foreignChats = await client.GetFromJsonAsync<ChatSessionRecord[]>($"/api/projects/{projectId}/chats?userId=bob", JsonOptions);
        Assert.Empty(foreignChats!);
        using var detached = await client.PutAsJsonAsync(
            $"/api/agents/jarvis/chat-sessions/{alice.ChatSessionId}/project?userId=alice", new ChatProjectWrite(null));
        Assert.Equal(HttpStatusCode.OK, detached.StatusCode);
    }

    [Theory]
    [InlineData("legacy", "Staging", false, false)]
    [InlineData("connect", "Development", true, true)]
    [InlineData("route", "Development", true, false)]
    [InlineData("settings", "Development", false, false)]
    [InlineData("wrong-scope", "Development", false, false)]
    [InlineData("delegated-user", "Development", false, false)]
    public async Task ProjectChats_EnforcesCallerPolicy(string caller, string environment, bool canRead, bool canWrite)
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("project-chats-policy");
        await using var factory = new SessionApiFactory(databaseConnection);
        using var client = factory.CreateClient();
        factory.Services.GetRequiredService<IHostEnvironment>().EnvironmentName = environment;
        var jwtConfig = BuildJwtConfig();
        jwtConfig["OpenParrot:Security:InternalMesh:ServiceName"] = OpenParrotServicePrincipals.Session;
        if (caller == "legacy")
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        else
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", caller == "delegated-user"
                ? IssueDelegatedSessionJwt("alice", UserRole.User)
                : TestJwt.IssueInternalServiceToken(jwtConfig, caller == "wrong-scope" ? "connect" : caller,
                    caller == "wrong-scope" ? OpenParrotSecurity.ScopeSettingsRead
                        : OpenParrotSecurity.ScopeSessionsRead + "," + OpenParrotSecurity.ScopeSessionsWrite));

        var projectId = Guid.NewGuid().ToString("N");
        using var list = await client.GetAsync($"/api/projects/{projectId}/chats?userId=alice");
        Assert.Equal(canRead ? HttpStatusCode.OK : HttpStatusCode.Forbidden, list.StatusCode);
        using var lookup = await client.GetAsync("/api/projects/chats/missing?userId=alice");
        Assert.Equal(canRead ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden, lookup.StatusCode);
        using var assign = await client.PutAsJsonAsync("/api/agents/jarvis/chat-sessions/missing/project?userId=alice", new ChatProjectWrite(projectId));
        Assert.Equal(canWrite ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden, assign.StatusCode);
    }

    [Fact]
    public async Task PostRunAndSteps_ThenReadBack_Works()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createRun = await client.PostAsJsonAsync("/api/runs", new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Status: RunStatus.Queued,
            CreatedAt: default), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, createRun.StatusCode);

        var createdRun = await createRun.Content.ReadFromJsonAsync<Run>(JsonOptions);
        Assert.NotNull(createdRun);

        var createStep = await client.PostAsJsonAsync($"/api/runs/{createdRun!.RunId}/steps", new RunStep(
            StepId: string.Empty,
            RunId: createdRun.RunId,
            StepOrder: 1,
            StepType: RunStepType.ModelRequest,
            Status: "completed",
            Name: "request",
            Input: "hello",
            Output: null,
            StartedAt: default,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, createStep.StatusCode);

        var updateRun = await client.PutAsJsonAsync($"/api/runs/{createdRun.RunId}", new RunUpdate(
            Status: RunStatus.Completed,
            StartedAt: DateTimeOffset.UtcNow.AddSeconds(-1),
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, updateRun.StatusCode);

        var runResponse = await client.GetAsync($"/api/runs/{createdRun.RunId}");
        var stepsResponse = await client.GetAsync($"/api/runs/{createdRun.RunId}/steps");

        Assert.Equal(HttpStatusCode.OK, runResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, stepsResponse.StatusCode);

        var run = await runResponse.Content.ReadFromJsonAsync<Run>(JsonOptions);
        var steps = await stepsResponse.Content.ReadFromJsonAsync<CursorPage<RunStep>>(JsonOptions);

        Assert.NotNull(run);
        Assert.Equal(RunStatus.Completed, run!.Status);
        Assert.NotNull(steps);
        Assert.Single(steps!.Items);
        Assert.Equal("request", steps.Items[0].Name);
    }

    [Fact]
    public async Task RunAuthority_AllowsLegacyWorkspaceBridgeInDevelopment()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-run-authority-legacy");

        await using var factory = new SessionApiFactory(databaseConnection);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(
            OpenParrotSecurity.ApiKeyHeader,
            "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var createResponse = await client.PostAsJsonAsync("/api/runs", new Run(
            RunId: string.Empty,
            AgentId: "vault-agent",
            UserId: "vault-owner",
            Channel: ChannelKind.App,
            Status: RunStatus.Queued,
            CreatedAt: default));
        var run = await createResponse.Content.ReadFromJsonAsync<Run>(JsonOptions);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        Assert.NotNull(run);

        using var response = await client.GetAsync(
            $"/api/internal/run-authority/{run!.RunId}?userId=vault-owner&agentId=vault-agent");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task GetRunSteps_UsesOpaqueCursorAndRejectsMalformedCursor()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api-run-step-cursor");
        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createRun = await client.PostAsJsonAsync("/api/runs", new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Status: RunStatus.Running,
            CreatedAt: default), CancellationToken.None);
        var run = await createRun.Content.ReadFromJsonAsync<Run>(JsonOptions);
        Assert.NotNull(run);

        foreach (var order in Enumerable.Range(1, 3))
        {
            var response = await client.PostAsJsonAsync($"/api/runs/{run!.RunId}/steps", new RunStep(
                StepId: string.Empty,
                RunId: run.RunId,
                StepOrder: order,
                StepType: RunStepType.ModelRequest,
                Status: "completed",
                Name: $"step-{order}",
                Input: null,
                Output: null,
                StartedAt: default,
                CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var firstResponse = await client.GetAsync($"/api/runs/{run!.RunId}/steps?limit=2");
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        var first = await firstResponse.Content.ReadFromJsonAsync<CursorPage<RunStep>>(JsonOptions);
        Assert.NotNull(first);
        Assert.Equal([1, 2], first!.Items.Select(step => step.StepOrder));
        Assert.False(string.IsNullOrWhiteSpace(first.NextCursor));

        var secondResponse = await client.GetAsync($"/api/runs/{run.RunId}/steps?limit=2&cursor={Uri.EscapeDataString(first.NextCursor!)}");
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        var second = await secondResponse.Content.ReadFromJsonAsync<CursorPage<RunStep>>(JsonOptions);
        Assert.NotNull(second);
        Assert.Equal(3, Assert.Single(second!.Items).StepOrder);
        Assert.Null(second.NextCursor);

        var invalidResponse = await client.GetAsync($"/api/runs/{run.RunId}/steps?cursor=not-a-cursor");
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
    }

    [Fact]
    public async Task PostAuditEvent_WithInsufficientScope_ReturnsForbidden()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        var response = await client.PostAsJsonAsync("/api/audit/events", new AuditEvent(
            EventId: string.Empty,
            Service: "connect",
            Scope: "telegram",
            Action: "outbound",
            AgentId: "jarvis",
            UserId: "u-1",
            Status: "queued",
            Details: "test",
            Timestamp: default), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task PostAuditEvent_Redacts_Pii_Secrets_And_AttachmentPaths()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var rawDetails = """
        {
          "requestId": "req-123",
          "message": "hello from user@example.com",
          "attachmentPath": "/workspace/data/raw/secret.txt",
          "token": "tok-secret-123",
          "error": "SMTP login failed for user@example.com with token tok-secret-123"
        }
        """;

        var response = await client.PostAsJsonAsync("/api/audit/events", new AuditEvent(
            EventId: string.Empty,
            Service: "OpenParrot.Connect",
            Scope: OpenParrotSecurity.ScopeMessagesWrite,
            Action: "RouteRequest",
            AgentId: "jarvis",
            UserId: "u-1",
            Status: "failed",
            Details: rawDetails,
            Timestamp: DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content.ReadFromJsonAsync<AuditEvent>(JsonOptions);
        Assert.NotNull(created);

        using var document = JsonDocument.Parse(created!.Details);
        var root = document.RootElement;
        Assert.Equal("connect.inbound.v1", root.GetProperty("schema").GetString());
        Assert.Equal("req-123", root.GetProperty("requestId").GetString());
        Assert.True(root.TryGetProperty("droppedFields", out var droppedFields));
        Assert.Contains(droppedFields.EnumerateArray().Select(value => value.GetString()), value => value == "error");
        Assert.Contains(droppedFields.EnumerateArray().Select(value => value.GetString()), value => value == "message");
        Assert.Contains(droppedFields.EnumerateArray().Select(value => value.GetString()), value => value == "attachmentPath");
        Assert.Contains(droppedFields.EnumerateArray().Select(value => value.GetString()), value => value == "token");
        Assert.DoesNotContain("user@example.com", created.Details, StringComparison.Ordinal);
        Assert.DoesNotContain("tok-secret-123", created.Details, StringComparison.Ordinal);
        Assert.DoesNotContain("/workspace/data/raw/secret.txt", created.Details, StringComparison.Ordinal);

        await using var connection = new NpgsqlConnection(databaseConnection);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"Details\" FROM \"AuditEvents\" LIMIT 1";
        var storedDetails = (string?)await command.ExecuteScalarAsync();
        Assert.NotNull(storedDetails);
        Assert.DoesNotContain("user@example.com", storedDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("tok-secret-123", storedDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("/workspace/data/raw/secret.txt", storedDetails, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostAuditEvent_Normalizes_KeyValue_Details_And_Redacts_FreeText_Errors()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsJsonAsync("/api/audit/events", new AuditEvent(
            EventId: string.Empty,
            Service: "OpenParrot.Route.Worker",
            Scope: "worker:retry",
            Action: "RequeueFailedRequest",
            AgentId: "jarvis",
            UserId: "u-1",
            Status: "retry",
            Details: "attempt=1/3; error=Mailbox for user@example.com stored at /tmp/secret.eml; worker=2",
            Timestamp: DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content.ReadFromJsonAsync<AuditEvent>(JsonOptions);
        Assert.NotNull(created);

        using var document = JsonDocument.Parse(created!.Details);
        var root = document.RootElement;
        Assert.Equal("route.worker.v1", root.GetProperty("schema").GetString());
        Assert.Equal("1/3", root.GetProperty("attempt").GetString());
        Assert.Equal(2L, root.GetProperty("worker").GetInt64());
        Assert.Equal("redacted", root.GetProperty("error").GetString());
        Assert.True(root.TryGetProperty("errorFingerprint", out _));
        Assert.DoesNotContain("user@example.com", created.Details, StringComparison.Ordinal);
        Assert.DoesNotContain("/tmp/secret.eml", created.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetRunByCorrelation_ReturnsMatchingRun()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createRun = await client.PostAsJsonAsync("/api/runs", new Run(
            RunId: string.Empty,
            AgentId: "scribe",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Status: RunStatus.Running,
            CreatedAt: default,
            CorrelationId: "delegation-123"), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, createRun.StatusCode);

        var response = await client.GetAsync("/api/runs/by-correlation/delegation-123");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var run = await response.Content.ReadFromJsonAsync<Run>(JsonOptions);
        Assert.NotNull(run);
        Assert.Equal("scribe", run!.AgentId);
        Assert.Equal("delegation-123", run.CorrelationId);
    }

    [Fact]
    public async Task SessionMessages_CanBeFilteredByUserAndChannel()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await client.PostAsJsonAsync("/api/sessions/jarvis/messages", new SessionMessage(
            MessageId: string.Empty,
            UserId: "u-1",
            Content: "hello",
            Channel: ChannelKind.App,
            Timestamp: DateTimeOffset.UtcNow.AddMinutes(-2),
            RunId: "run-1",
            Role: SessionMessageRole.User,
            Kind: SessionMessageKind.User), CancellationToken.None);

        await client.PostAsJsonAsync("/api/sessions/jarvis/messages", new SessionMessage(
            MessageId: string.Empty,
            UserId: "u-1",
            Content: "reply",
            Channel: ChannelKind.App,
            Timestamp: DateTimeOffset.UtcNow.AddMinutes(-1),
            RunId: "run-1",
            Role: SessionMessageRole.Assistant,
            Kind: SessionMessageKind.Assistant), CancellationToken.None);

        await client.PostAsJsonAsync("/api/sessions/jarvis/messages", new SessionMessage(
            MessageId: string.Empty,
            UserId: "u-2",
            Content: "other",
            Channel: ChannelKind.Telegram,
            Timestamp: DateTimeOffset.UtcNow,
            RunId: "run-2",
            Role: SessionMessageRole.User,
            Kind: SessionMessageKind.User), CancellationToken.None);

        var response = await client.GetAsync("/api/sessions/jarvis/messages?userId=u-1&channel=App&limit=10");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await response.Content.ReadFromJsonAsync<CursorPage<SessionMessage>>(JsonOptions);
        var messages = page?.Items;
        Assert.NotNull(messages);
        Assert.Equal(2, messages!.Count);
        Assert.All(messages, message => Assert.Equal("u-1", message.UserId));
        Assert.All(messages, message => Assert.Equal(ChannelKind.App, message.Channel));
        Assert.Equal(SessionMessageRole.User, messages[0].Role);
    }

    [Fact]
    public async Task NotificationsEndpoint_ReturnsOrderedNotifications_WithUnreadCounts_AndLimit()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var oldestTimestamp = DateTimeOffset.UtcNow.AddMinutes(-3);
        var middleTimestamp = DateTimeOffset.UtcNow.AddMinutes(-2);
        var newestTimestamp = DateTimeOffset.UtcNow.AddMinutes(-1);

        var oldestResponse = await client.PostAsJsonAsync("/api/notifications", new UserNotificationCreate(
            UserId: "u-1",
            Source: "session",
            Severity: "info",
            Title: "oldest",
            Message: "first",
            CreatedAt: oldestTimestamp), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Created, oldestResponse.StatusCode);

        var middleResponse = await client.PostAsJsonAsync("/api/notifications", new UserNotificationCreate(
            UserId: "u-1",
            Source: "session",
            Severity: "warning",
            Title: "middle",
            Message: "second",
            CreatedAt: middleTimestamp), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Created, middleResponse.StatusCode);

        var newestResponse = await client.PostAsJsonAsync("/api/notifications", new UserNotificationCreate(
            UserId: "u-1",
            Source: "session",
            Severity: "error",
            Title: "newest",
            Message: "third",
            CreatedAt: newestTimestamp), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Created, newestResponse.StatusCode);

        var oldest = await oldestResponse.Content.ReadFromJsonAsync<UserNotificationRecord>(JsonOptions);
        Assert.NotNull(oldest);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SessionDbContext>();
            var storedOldest = await db.UserNotifications.SingleAsync(x => x.NotificationId == oldest!.NotificationId);
            storedOldest.ReadAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var response = await client.GetAsync("/api/notifications?userId=u-1&limit=2&unreadOnly=false");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<UserNotificationListResponse>(JsonOptions);
        Assert.NotNull(payload);
        Assert.Equal(2, payload!.UnreadCount);
        Assert.Equal(2, payload.Notifications.Count);
        Assert.Equal("newest", payload.Notifications[0].Title);
        Assert.Equal("middle", payload.Notifications[1].Title);
        Assert.False(string.IsNullOrWhiteSpace(payload.NextCursor));

        var nextPageResponse = await client.GetAsync($"/api/notifications?userId=u-1&limit=2&cursor={Uri.EscapeDataString(payload.NextCursor!)}");
        var nextPage = await nextPageResponse.Content.ReadFromJsonAsync<UserNotificationListResponse>(JsonOptions);
        Assert.Equal(HttpStatusCode.OK, nextPageResponse.StatusCode);
        Assert.Equal("oldest", Assert.Single(nextPage!.Items).Title);
        Assert.Null(nextPage.NextCursor);

        var invalidCursorResponse = await client.GetAsync("/api/notifications?userId=u-1&cursor=not-a-cursor");
        Assert.Equal(HttpStatusCode.BadRequest, invalidCursorResponse.StatusCode);

        var unreadOnlyResponse = await client.GetAsync("/api/notifications?userId=u-1&limit=10&unreadOnly=true");

        Assert.Equal(HttpStatusCode.OK, unreadOnlyResponse.StatusCode);

        var unreadOnlyPayload = await unreadOnlyResponse.Content.ReadFromJsonAsync<UserNotificationListResponse>(JsonOptions);
        Assert.NotNull(unreadOnlyPayload);
        Assert.Equal(2, unreadOnlyPayload!.UnreadCount);
        Assert.Equal(2, unreadOnlyPayload.Notifications.Count);
        Assert.All(unreadOnlyPayload.Notifications, notification => Assert.Null(notification.ReadAt));
        Assert.Equal("newest", unreadOnlyPayload.Notifications[0].Title);
        Assert.Equal("middle", unreadOnlyPayload.Notifications[1].Title);
    }

    [Fact]
    public async Task UserJwt_SessionMessages_IgnoreSpoofedUserId_AndReturnOnlyOwnMessages()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await internalClient.PostAsJsonAsync("/api/sessions/jarvis/messages", new SessionMessage(
            MessageId: string.Empty,
            UserId: "user-alice",
            Content: "alice-one",
            Channel: ChannelKind.App,
            Timestamp: DateTimeOffset.UtcNow.AddMinutes(-2),
            RunId: "run-1",
            Role: SessionMessageRole.User,
            Kind: SessionMessageKind.User), CancellationToken.None);

        await internalClient.PostAsJsonAsync("/api/sessions/jarvis/messages", new SessionMessage(
            MessageId: string.Empty,
            UserId: "user-bob",
            Content: "bob-one",
            Channel: ChannelKind.App,
            Timestamp: DateTimeOffset.UtcNow.AddMinutes(-1),
            RunId: "run-2",
            Role: SessionMessageRole.User,
            Kind: SessionMessageKind.User), CancellationToken.None);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueDelegatedSessionJwt("user-alice", UserRole.User));

        var response = await client.GetAsync("/api/sessions/jarvis/messages?userId=user-bob&channel=App&limit=10");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await response.Content.ReadFromJsonAsync<CursorPage<SessionMessage>>(JsonOptions);
        var messages = page?.Items;
        Assert.NotNull(messages);
        var message = Assert.Single(messages!);
        Assert.Equal("user-alice", message.UserId);
        Assert.Equal("alice-one", message.Content);
    }

    [Fact]
    public async Task UserJwt_RuntimeInfo_IgnoresSpoofedUserId_AndReturnsOwnConversationOnly()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var aliceRunResponse = await internalClient.PostAsJsonAsync("/api/runs", new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "user-alice",
            Channel: ChannelKind.App,
            Status: RunStatus.Completed,
            CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-2)), CancellationToken.None);
        var aliceRun = await aliceRunResponse.Content.ReadFromJsonAsync<Run>(JsonOptions);
        Assert.NotNull(aliceRun);

        await internalClient.PostAsJsonAsync($"/api/runs/{aliceRun!.RunId}/steps", new RunStep(
            StepId: string.Empty,
            RunId: aliceRun.RunId,
            StepOrder: 1,
            StepType: RunStepType.ModelResponse,
            Status: "completed",
            Name: "OpenAI",
            Input: null,
            Output: """{"provider":"OpenAI","model":"gpt-5.4-mini","inputTokens":100,"outputTokens":25,"totalTokens":125,"items":[]}""",
            StartedAt: DateTimeOffset.UtcNow.AddMinutes(-2),
            CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-2)), CancellationToken.None);

        await internalClient.PostAsJsonAsync("/api/sessions/jarvis/messages", new SessionMessage(
            MessageId: string.Empty,
            UserId: "user-alice",
            Content: "alice-final",
            Channel: ChannelKind.App,
            Timestamp: DateTimeOffset.UtcNow.AddMinutes(-2),
            RunId: aliceRun.RunId,
            Role: SessionMessageRole.Assistant,
            Kind: SessionMessageKind.Assistant), CancellationToken.None);

        var bobRunResponse = await internalClient.PostAsJsonAsync("/api/runs", new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "user-bob",
            Channel: ChannelKind.App,
            Status: RunStatus.Completed,
            CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-1)), CancellationToken.None);
        var bobRun = await bobRunResponse.Content.ReadFromJsonAsync<Run>(JsonOptions);
        Assert.NotNull(bobRun);

        await internalClient.PostAsJsonAsync($"/api/runs/{bobRun!.RunId}/steps", new RunStep(
            StepId: string.Empty,
            RunId: bobRun.RunId,
            StepOrder: 1,
            StepType: RunStepType.ModelResponse,
            Status: "completed",
            Name: "Anthropic",
            Input: null,
            Output: """{"provider":"Anthropic","model":"claude-3-7-sonnet","inputTokens":200,"outputTokens":40,"totalTokens":240,"items":[]}""",
            StartedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-1)), CancellationToken.None);

        await internalClient.PostAsJsonAsync("/api/sessions/jarvis/messages", new SessionMessage(
            MessageId: string.Empty,
            UserId: "user-bob",
            Content: "bob-final",
            Channel: ChannelKind.App,
            Timestamp: DateTimeOffset.UtcNow.AddMinutes(-1),
            RunId: bobRun.RunId,
            Role: SessionMessageRole.Assistant,
            Kind: SessionMessageKind.Assistant), CancellationToken.None);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueDelegatedSessionJwt("user-alice", UserRole.User));

        var response = await client.GetAsync("/api/sessions/jarvis/runtime-info?userId=user-bob&channel=App");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var runtimeInfo = await response.Content.ReadFromJsonAsync<SessionRuntimeInfo>(JsonOptions);
        Assert.NotNull(runtimeInfo);
        Assert.Equal(aliceRun.RunId, runtimeInfo!.RunId);
        Assert.Equal("OpenAI", runtimeInfo.Provider);
        Assert.Equal("gpt-5.4-mini", runtimeInfo.Model);
    }

    [Fact]
    public async Task TaskEndpoints_SupportCreateDispatchFailAndDelete()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createResponse = await client.PostAsJsonAsync("/api/tasks", new AgentTaskCreate(
            UserId: "u-1",
            AgentId: "jarvis",
            Title: "Backlog task",
            Description: "Investigate failure"), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var created = await createResponse.Content.ReadFromJsonAsync<AgentTask>(JsonOptions);
        Assert.NotNull(created);

        var listResponse = await client.GetAsync("/api/tasks?userId=u-1");

        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);

        var listed = await listResponse.Content.ReadFromJsonAsync<CursorPage<AgentTask>>(JsonOptions);
        Assert.NotNull(listed);
        Assert.Single(listed!.Items);
        Assert.Equal(AgentTaskStatus.Backlog, listed.Items[0].Status);

        var dispatchResponse = await client.PostAsJsonAsync($"/api/tasks/{created!.TaskId}/dispatch", new AgentTaskDispatchRequest("u-1"), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, dispatchResponse.StatusCode);

        var dispatched = await dispatchResponse.Content.ReadFromJsonAsync<AgentTask>(JsonOptions);
        Assert.NotNull(dispatched);
        Assert.Equal(AgentTaskStatus.Todos, dispatched!.Status);

        var failResponse = await client.PostAsJsonAsync(
            $"/api/tasks/by-correlation/{Uri.EscapeDataString(AgentTaskCorrelation.Build(created.TaskId))}/fail",
            new AgentTaskFailureRequest("queue exhausted"),
            CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, failResponse.StatusCode);

        var failed = await failResponse.Content.ReadFromJsonAsync<AgentTask>(JsonOptions);
        Assert.NotNull(failed);
        Assert.Equal(AgentTaskStatus.Failed, failed!.Status);
        Assert.Equal("queue exhausted", failed.FailureReason);

        var deleteResponse = await client.DeleteAsync($"/api/tasks/{created.TaskId}?userId=u-1");

        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var getDeleted = await client.GetAsync($"/api/tasks/{created.TaskId}?userId=u-1");

        Assert.Equal(HttpStatusCode.NotFound, getDeleted.StatusCode);
    }

    [Fact]
    public async Task TaskEndpoints_AllowDeletingBacklogTasks_AndRejectDeletingTodos()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createBacklogResponse = await client.PostAsJsonAsync("/api/tasks", new AgentTaskCreate(
            UserId: "u-1",
            AgentId: "jarvis",
            Title: "Draft task",
            Description: "Delete from backlog"), CancellationToken.None);

        var backlog = await createBacklogResponse.Content.ReadFromJsonAsync<AgentTask>(JsonOptions);
        Assert.NotNull(backlog);

        var deleteBacklogResponse = await client.DeleteAsync($"/api/tasks/{backlog!.TaskId}?userId=u-1");

        Assert.Equal(HttpStatusCode.NoContent, deleteBacklogResponse.StatusCode);

        var createTodoResponse = await client.PostAsJsonAsync("/api/tasks", new AgentTaskCreate(
            UserId: "u-1",
            AgentId: "jarvis",
            Title: "Queued task",
            Description: "Cannot delete while queued"), CancellationToken.None);

        var todo = await createTodoResponse.Content.ReadFromJsonAsync<AgentTask>(JsonOptions);
        Assert.NotNull(todo);

        var dispatchResponse = await client.PostAsJsonAsync($"/api/tasks/{todo!.TaskId}/dispatch", new AgentTaskDispatchRequest("u-1"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, dispatchResponse.StatusCode);

        var deleteTodoResponse = await client.DeleteAsync($"/api/tasks/{todo.TaskId}?userId=u-1");

        Assert.Equal(HttpStatusCode.BadRequest, deleteTodoResponse.StatusCode);
        var error = await deleteTodoResponse.Content.ReadAsStringAsync(CancellationToken.None);
        Assert.Contains("Only backlog, configured, done, or failed tasks can be deleted.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TaskEndpoints_ReturnResultSummaryAfterCorrelatedRunCompletion()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createResponse = await client.PostAsJsonAsync("/api/tasks", new AgentTaskCreate(
            UserId: "u-1",
            AgentId: "jarvis",
            Title: "Schedule work",
            Description: "Create the job"), CancellationToken.None);

        var created = await createResponse.Content.ReadFromJsonAsync<AgentTask>(JsonOptions);
        Assert.NotNull(created);

        var dispatchResponse = await client.PostAsJsonAsync($"/api/tasks/{created!.TaskId}/dispatch", new AgentTaskDispatchRequest("u-1"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, dispatchResponse.StatusCode);

        var createRun = await client.PostAsJsonAsync("/api/runs", new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.Web,
            Status: RunStatus.Running,
            CreatedAt: DateTimeOffset.UtcNow,
            StartedAt: DateTimeOffset.UtcNow,
            CorrelationId: AgentTaskCorrelation.Build(created.TaskId)), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, createRun.StatusCode);

        var run = await createRun.Content.ReadFromJsonAsync<Run>(JsonOptions);
        Assert.NotNull(run);

        var stepResponse = await client.PostAsJsonAsync($"/api/runs/{run!.RunId}/steps", new RunStep(
            StepId: string.Empty,
            RunId: run.RunId,
            StepOrder: 1,
            StepType: RunStepType.FinalResponseStored,
            Status: "completed",
            Name: "final-response",
            Input: null,
            Output: "Configured the skill and the scheduled job.",
            StartedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, stepResponse.StatusCode);

        var updateRun = await client.PutAsJsonAsync($"/api/runs/{run.RunId}", new RunUpdate(
            Status: RunStatus.Completed,
            StartedAt: run.StartedAt,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, updateRun.StatusCode);

        var getTask = await client.GetAsync($"/api/tasks/{created.TaskId}?userId=u-1");
        Assert.Equal(HttpStatusCode.OK, getTask.StatusCode);

        var task = await getTask.Content.ReadFromJsonAsync<AgentTask>(JsonOptions);
        Assert.NotNull(task);
        Assert.Equal(AgentTaskStatus.Done, task!.Status);
        Assert.Equal("Configured the skill and the scheduled job.", task.ResultSummary);
    }

    [Fact]
    public async Task TaskEndpoints_ReturnConfiguredStatusForConfigOnlyRun()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createResponse = await client.PostAsJsonAsync("/api/tasks", new AgentTaskCreate(
            UserId: "u-1",
            AgentId: "jarvis",
            Title: "Schedule work",
            Description: "Create the job"), CancellationToken.None);

        var created = await createResponse.Content.ReadFromJsonAsync<AgentTask>(JsonOptions);
        Assert.NotNull(created);

        var dispatchResponse = await client.PostAsJsonAsync($"/api/tasks/{created!.TaskId}/dispatch", new AgentTaskDispatchRequest("u-1"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, dispatchResponse.StatusCode);

        var createRun = await client.PostAsJsonAsync("/api/runs", new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.Web,
            Status: RunStatus.Running,
            CreatedAt: DateTimeOffset.UtcNow,
            StartedAt: DateTimeOffset.UtcNow,
            CorrelationId: AgentTaskCorrelation.Build(created.TaskId)), CancellationToken.None);

        var run = await createRun.Content.ReadFromJsonAsync<Run>(JsonOptions);
        Assert.NotNull(run);

        await client.PostAsJsonAsync($"/api/runs/{run!.RunId}/steps", new RunStep(
            StepId: string.Empty,
            RunId: run.RunId,
            StepOrder: 1,
            StepType: RunStepType.ToolCallCompleted,
            Status: "completed",
            Name: "settings_write",
            Input: "{\"resourceType\":\"skill\",\"name\":\"weather-digest\",\"description\":\"Weather digest\",\"markdown\":\"# Skill\"}",
            Output: "{\"resourceType\":\"skill\",\"skill\":{\"name\":\"weather-digest\",\"description\":\"Weather digest\",\"markdown\":\"# Skill\",\"updatedAt\":\"2026-04-14T08:00:00Z\"}}",
            StartedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        await client.PostAsJsonAsync($"/api/runs/{run.RunId}/steps", new RunStep(
            StepId: string.Empty,
            RunId: run.RunId,
            StepOrder: 2,
            StepType: RunStepType.ToolCallCompleted,
            Status: "completed",
            Name: "settings_write",
            Input: "{\"resourceType\":\"job\",\"jobs\":[{\"jobId\":\"daily-weather\",\"name\":\"Daily weather\",\"description\":\"Send the digest\",\"schedule\":\"0 7 * * *\",\"message\":\"Send the digest\",\"enabled\":true,\"timeZone\":\"Europe/Berlin\"}]}",
            Output: "{}",
            StartedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        await client.PostAsJsonAsync($"/api/runs/{run.RunId}/steps", new RunStep(
            StepId: string.Empty,
            RunId: run.RunId,
            StepOrder: 3,
            StepType: RunStepType.FinalResponseStored,
            Status: "completed",
            Name: "final-response",
            Input: null,
            Output: "Configured the skill and schedule.",
            StartedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        var updateRun = await client.PutAsJsonAsync($"/api/runs/{run.RunId}", new RunUpdate(
            Status: RunStatus.Completed,
            StartedAt: run.StartedAt,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, updateRun.StatusCode);

        var getTask = await client.GetAsync($"/api/tasks/{created.TaskId}?userId=u-1");
        var task = await getTask.Content.ReadFromJsonAsync<AgentTask>(JsonOptions);

        Assert.NotNull(task);
        Assert.Equal(AgentTaskStatus.Configured, task!.Status);
        Assert.NotNull(task.ConfiguredArtifacts);
        Assert.Single(task.ConfiguredArtifacts!.Skills);
        Assert.Single(task.ConfiguredArtifacts.Jobs);
        Assert.Equal("jarvis", task.ConfiguredArtifacts.Skills[0].AgentId);
        Assert.Equal("weather-digest", task.ConfiguredArtifacts.Skills[0].Name);
        Assert.Null(task.ConfiguredArtifacts.Skills[0].ShortName);
        Assert.Equal("daily-weather", task.ConfiguredArtifacts.Jobs[0].JobId);
    }

    [Fact]
    public async Task GetRunsByJob_ReturnsRecentRunsWithFinalSummary()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        for (var index = 0; index < 4; index += 1)
        {
            var createRun = await client.PostAsJsonAsync("/api/runs", new Run(
                RunId: string.Empty,
                AgentId: "jarvis",
                UserId: $"u-{index}",
                Channel: ChannelKind.Schedule,
                Status: RunStatus.Running,
                CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-index),
                StartedAt: DateTimeOffset.UtcNow.AddMinutes(-index),
                JobId: "daily-weather"), CancellationToken.None);

            var run = await createRun.Content.ReadFromJsonAsync<Run>(JsonOptions);
            Assert.NotNull(run);

            await client.PostAsJsonAsync($"/api/runs/{run!.RunId}/steps", new RunStep(
                StepId: string.Empty,
                RunId: run.RunId,
                StepOrder: 1,
                StepType: RunStepType.FinalResponseStored,
                Status: "completed",
                Name: "final-response",
                Input: null,
                Output: $"summary-{index}",
                StartedAt: DateTimeOffset.UtcNow.AddMinutes(-index),
                CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-index)), CancellationToken.None);

            await client.PutAsJsonAsync($"/api/runs/{run.RunId}", new RunUpdate(
                Status: RunStatus.Completed,
                StartedAt: run.StartedAt,
                CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-index)), CancellationToken.None);
        }

        var response = await client.GetAsync("/api/runs/by-job/jarvis/daily-weather?limit=3");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await response.Content.ReadFromJsonAsync<CursorPage<JobRunSummary>>(JsonOptions);
        var runs = page?.Items;
        Assert.NotNull(runs);
        Assert.Equal(3, runs!.Count);
        Assert.All(runs, run => Assert.Equal("daily-weather", run.JobId));
        Assert.Equal("summary-0", runs[0].ResultSummary);
    }

    [Fact]
    public async Task GetRunsByAgent_ReturnsRecentRunsAcrossJobs()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        for (var index = 0; index < 4; index += 1)
        {
            var createRun = await client.PostAsJsonAsync("/api/runs", new Run(
                RunId: string.Empty,
                AgentId: "jarvis",
                UserId: $"u-{index}",
                Channel: ChannelKind.Schedule,
                Status: RunStatus.Running,
                CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-index),
                StartedAt: DateTimeOffset.UtcNow.AddMinutes(-index),
                JobId: index % 2 == 0 ? "daily-weather" : "weekly-report"), CancellationToken.None);

            var run = await createRun.Content.ReadFromJsonAsync<Run>(JsonOptions);
            Assert.NotNull(run);

            await client.PostAsJsonAsync($"/api/runs/{run!.RunId}/steps", new RunStep(
                StepId: string.Empty,
                RunId: run.RunId,
                StepOrder: 1,
                StepType: RunStepType.FinalResponseStored,
                Status: "completed",
                Name: "final-response",
                Input: null,
                Output: $"summary-{index}",
                StartedAt: DateTimeOffset.UtcNow.AddMinutes(-index),
                CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-index)), CancellationToken.None);

            await client.PutAsJsonAsync($"/api/runs/{run.RunId}", new RunUpdate(
                Status: RunStatus.Completed,
                StartedAt: run.StartedAt,
                CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-index)), CancellationToken.None);
        }

        var response = await client.GetAsync("/api/runs/by-agent/jarvis?limit=3");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await response.Content.ReadFromJsonAsync<CursorPage<JobRunSummary>>(JsonOptions);
        var runs = page?.Items;
        Assert.NotNull(runs);
        Assert.Equal(3, runs!.Count);
        Assert.All(runs, run => Assert.Equal("jarvis", run.AgentId));
        Assert.Equal("summary-0", runs[0].ResultSummary);
    }

    [Fact]
    public async Task GetRunAndRecentRuns_ExposeAggregatedUsageStatistics()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");

        await using var factory = new SessionApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createRun = await client.PostAsJsonAsync("/api/runs", new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.Web,
            Status: RunStatus.Completed,
            CreatedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        var run = await createRun.Content.ReadFromJsonAsync<Run>(JsonOptions);
        Assert.NotNull(run);

        const string usageStepId = "usage-step-1";
        await client.PostAsJsonAsync($"/api/runs/{run!.RunId}/steps", new RunStep(
            StepId: usageStepId,
            RunId: run.RunId,
            StepOrder: 0,
            StepType: RunStepType.ModelResponse,
            Status: "completed",
            Name: "OpenAI",
            Input: null,
            Output: null,
            StartedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow,
            Provider: "OpenAI",
            Model: "gpt-5.4-mini"), CancellationToken.None);

        await client.PostAsJsonAsync("/api/usage", new UsageRecordSubmission(
            RunId: run.RunId,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.Web,
            Provider: "OpenAI",
            Model: "gpt-5.4-mini",
            InputTokens: 120,
            OutputTokens: 50,
            EstimatedCost: 0.014m,
            OccurredAt: DateTimeOffset.UtcNow,
            StepId: usageStepId,
            UsageId: "usage-session-api-1"), JsonOptions);

        var runResponse = await client.GetAsync($"/api/runs/{run.RunId}");
        var recentRunsResponse = await client.GetAsync("/api/runs/by-agent/jarvis?limit=10");

        Assert.Equal(HttpStatusCode.OK, runResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, recentRunsResponse.StatusCode);

        var storedRun = await runResponse.Content.ReadFromJsonAsync<Run>(JsonOptions);
        var recentPage = await recentRunsResponse.Content.ReadFromJsonAsync<CursorPage<JobRunSummary>>(JsonOptions);
        var recentRuns = recentPage?.Items;

        Assert.NotNull(storedRun);
        Assert.Equal(120, storedRun!.InputTokens);
        Assert.Equal(50, storedRun.OutputTokens);
        Assert.Equal(0.014m, storedRun.EstimatedCost);

        Assert.NotNull(recentRuns);
        var recentRun = Assert.Single(recentRuns!);
        Assert.Equal(120, recentRun.InputTokens);
        Assert.Equal(50, recentRun.OutputTokens);
        Assert.Equal(0.014m, recentRun.EstimatedCost);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(365)]
    [InlineData(730)]
    public async Task StatisticsUsers_AcceptsConfiguredRange_AndReturnsSparseUsage(int days)
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session-api");
        var rangeTo = DateTimeOffset.UtcNow;
        var rangeFrom = rangeTo.AddDays(-days);
        var occurredAt = rangeTo.AddDays(-days + 15);

        await using var factory = new SessionApiFactory(databaseConnection);
        _ = factory.CreateClient();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SessionDbContext>();
            db.Runs.Add(new RunEntity
            {
                RunId = "sparse-90-day-run",
                AgentId = "jarvis",
                UserId = "sparse-user",
                Channel = (int)ChannelKind.App,
                Status = (int)RunStatus.Completed,
                CreatedAt = occurredAt,
                StartedAt = occurredAt,
                CompletedAt = occurredAt
            });
            db.RunSteps.Add(new RunStepEntity
            {
                StepId = "sparse-90-day-step",
                RunId = "sparse-90-day-run",
                StepOrder = 1,
                StepType = (int)RunStepType.ModelResponse,
                Status = "completed",
                Name = "OpenRouter",
                Provider = "OpenRouter",
                Model = "google/gemini-3.8-flash",
                StartedAt = occurredAt,
                CompletedAt = occurredAt
            });
            db.UsageRecords.Add(new UsageRecordEntity
            {
                UsageId = "sparse-90-day-usage",
                RunId = "sparse-90-day-run",
                StepId = "sparse-90-day-step",
                AgentId = "jarvis",
                UserId = "sparse-user",
                Channel = (int)ChannelKind.App,
                Provider = "OpenRouter",
                Model = "google/gemini-3.8-flash",
                InputTokens = 120,
                OutputTokens = 30,
                EstimatedCost = 0.001m,
                OccurredAt = occurredAt
            });
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueDelegatedToken(
                BuildJwtConfig(),
                "statistics-admin",
                UserRole.Admin,
                OpenParrotServicePrincipals.Connect,
                OpenParrotServicePrincipals.Session,
                [OpenParrotSecurity.ScopeSessionsRead, OpenParrotCapabilities.SessionMonitoringAdmin],
                null,
                "test-certificate-binding"));

        var response = await client.GetAsync(
            $"/api/statistics/usage/by-user?from={Uri.EscapeDataString(rangeFrom.ToString("O"))}&to={Uri.EscapeDataString(rangeTo.ToString("O"))}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = await response.Content.ReadFromJsonAsync<IReadOnlyList<StatisticsUserUsage>>(JsonOptions);
        var row = Assert.Single(rows!);
        Assert.Equal("sparse-user", row.UserId);
        Assert.Equal(120, row.InputTokens);
        Assert.Equal(30, row.OutputTokens);
    }

    private sealed class CurrencyTestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new CurrencyTestHandler());
        private sealed class CurrencyTestHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                => Task.FromResult(request.RequestUri!.AbsolutePath.StartsWith("/api/settings/runtime/billing-currency", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new BillingCurrency("USD", true)) }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<ProviderPricingSnapshot>()) });
        }
    }

    private sealed class SessionApiFactory(string databaseConnection) : WebApplicationFactory<SessionStore>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:SettingsBaseUrl", "http://settings.test");
            builder.ConfigureServices(services => services.AddSingleton<IHttpClientFactory>(new CurrencyTestHttpClientFactory()));
            builder.UseSetting("OpenParrot:SessionConnectionString", databaseConnection);
            builder.UseSetting("OpenParrot:Security:ClientApiKey", "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            builder.UseSetting("OpenParrot:Security:ClientApiKeyEnabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientUserId", "integration-user");
            builder.UseSetting("OpenParrot:Security:ClientAllowedAgentIds", "jarvis,agent-1,shared-helper,alice-agent,bob-agent");
            builder.UseSetting("OpenParrot:Security:ClientScopes", string.Join(',', OpenParrotSecurity.ScopeMessagesWrite, OpenParrotSecurity.ScopeTelegramInbound));
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:Security:InternalScopes", string.Join(',', OpenParrotSecurity.ScopeRouteWrite, OpenParrotSecurity.ScopeRouteRead, OpenParrotSecurity.ScopeSessionsWrite, OpenParrotSecurity.ScopeSessionsRead, OpenParrotSecurity.ScopeSettingsRead, OpenParrotSecurity.ScopeAuditWrite, OpenParrotSecurity.ScopeTelegramOutbound));
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", JwtIssuer);
        }
    }

}
