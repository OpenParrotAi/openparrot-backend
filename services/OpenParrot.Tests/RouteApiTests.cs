using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class RouteApiTests(PostgresFixture postgres)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task Healthz_ReturnsLiveness()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(databaseConnection);

        var client = factory.CreateClient();
        var response = await client.GetAsync("/healthz");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"status\":\"ok\"", body, StringComparison.Ordinal);
        Assert.Contains("\"service\":\"route\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Readiness_PendingCleanupDoesNotFailLiveness_AndClearsMissingClaims()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("route-readiness-cleanup");
        await using var factory = new RouteApiFactory(connection, disableHostedServices: true);
        using var client = factory.CreateClient();
        using var initiallyReady = await client.GetAsync("/readyz");
        Assert.Equal(HttpStatusCode.OK, initiallyReady.StatusCode);
        var execution = factory.Services.GetRequiredService<RouteExecutionContext>();
        execution.RequireReconciliation(long.MaxValue);
        using var pending = await client.GetAsync("/readyz");
        using var live = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, pending.StatusCode);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        using var recovery = ActivatorUtilities.CreateInstance<RouteClaimRecoveryService>(factory.Services);
        await recovery.RecoverOneAsync(CancellationToken.None);
        Assert.False(execution.HasPendingReconciliation);
        using var recovered = await client.GetAsync("/readyz");
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("unclaimed")]
    [InlineData("claimed")]
    public async Task LegacyDequeue_ReturnsConflictWithoutChangingQueueOrActivity(string state)
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-retired-dequeue");
        await using var factory = new RouteApiFactory(databaseConnection, disableHostedServices: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        long? queueItemId = null;
        if (state != "empty")
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            var item = new RouteQueueItem
            {
                AgentId = "jarvis", UserId = "u-1", Message = "pending work", ChatSessionId = "chat-1",
                RequestedAt = DateTimeOffset.UtcNow, EnqueuedAt = DateTimeOffset.UtcNow,
                ProcessGeneration = state == "claimed" ? "live-process" : null,
                ClaimedAt = state == "claimed" ? DateTimeOffset.UtcNow : null,
                RunId = state == "claimed" ? "run-1" : null
            };
            db.QueueItems.Add(item);
            await db.SaveChangesAsync();
            queueItemId = item.Id;
            if (state == "claimed")
            {
                db.ChatActivities.Add(new RouteChatActivity { QueueItemId = item.Id, ChatSessionId = "chat-1" });
                await db.SaveChangesAsync();
            }
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await client.GetAsync("/api/route/jarvis/next");
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("route_dequeue_retired", problem!["code"]!.GetValue<string>());
        }

        using var verificationScope = factory.Services.CreateScope();
        var actual = verificationScope.ServiceProvider.GetRequiredService<RouteDbContext>();
        Assert.Equal(state == "empty" ? 0 : 1, await actual.QueueItems.CountAsync());
        Assert.Equal(state == "claimed" ? 1 : 0, await actual.ChatActivities.CountAsync());
        if (queueItemId is not null)
        {
            var retained = await actual.QueueItems.SingleAsync();
            Assert.Equal(queueItemId, retained.Id);
            Assert.Equal("pending work", retained.Message);
            Assert.Equal(state == "claimed" ? "live-process" : null, retained.ProcessGeneration);
            Assert.Equal(state == "claimed" ? "run-1" : null, retained.RunId);
            Assert.Equal(state == "claimed", retained.ClaimedAt is not null);
        }
    }

    [Fact]
    public async Task LegacyDequeue_StillRequiresAuthentication()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-retired-auth");
        await using var factory = new RouteApiFactory(databaseConnection, disableHostedServices: true);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/route/jarvis/next");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RouteRequest_WithSameIdempotencyKey_DoesNotDuplicateQueueItem()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var request = new AgentRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Message: "hello",
            Channel: ChannelKind.Web,
            RequestedAt: DateTimeOffset.UtcNow,
            CorrelationId: "message-123");

        await using var factory = new RouteApiFactory(
            databaseConnection,
            sessionHttpClientFactory: new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.Accepted)));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.IdempotencyKeyHeader, "message-123");

        var firstResponse = await client.PostAsJsonAsync("/api/route", request, JsonOptions);
        var secondResponse = await client.PostAsJsonAsync("/api/route", request, JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, secondResponse.StatusCode);

        var first = await firstResponse.Content.ReadFromJsonAsync<RoutedRequest>(JsonOptions);
        var second = await secondResponse.Content.ReadFromJsonAsync<RoutedRequest>(JsonOptions);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first!.RequestId, second!.RequestId);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Equal(1, await db.QueueItems.CountAsync());
            Assert.Equal(1, await db.RouteIdempotencyRecords.CountAsync());
        }
    }

    [Fact]
    public async Task RouteRequest_WithSameIdempotencyKeyAndDifferentPayload_ReturnsConflict()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var request = new AgentRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Message: "hello",
            Channel: ChannelKind.Web,
            RequestedAt: DateTimeOffset.UtcNow,
            CorrelationId: "message-123");

        await using var factory = new RouteApiFactory(
            databaseConnection,
            sessionHttpClientFactory: new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.Accepted)));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.IdempotencyKeyHeader, "message-123");

        var firstResponse = await client.PostAsJsonAsync("/api/route", request, JsonOptions);
        var conflictResponse = await client.PostAsJsonAsync("/api/route", request with { Message = "different" }, JsonOptions);

        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Equal(1, await db.QueueItems.CountAsync());
            Assert.Equal(1, await db.RouteIdempotencyRecords.CountAsync());
        }
    }

    [Fact]
    public async Task GetDeadLetters_ReturnsOk_AndRows()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(databaseConnection);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.DeadLetters.Add(new DeadLetterItem
            {
                AgentId = "jarvis",
                UserId = "u-1",
                Message = "dead message",
                Channel = 1,
                AttemptCount = 2,
                LastError = "boom",
                RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                FailedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });

            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/dead-letters?agentId=jarvis&limit=20");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("dead message", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeleteDeadLetter_RemovesSelectedRow()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(databaseConnection);

        long deadLetterId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.EnsureCreatedAsync();

            var entity = new DeadLetterItem
            {
                AgentId = "jarvis",
                UserId = "u-1",
                Message = "dead message",
                Channel = (int)ChannelKind.Web,
                AttemptCount = 2,
                LastError = "boom",
                RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                FailedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            };

            db.DeadLetters.Add(entity);
            await db.SaveChangesAsync();
            deadLetterId = entity.Id;
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.DeleteAsync($"/api/route/dead-letters/{deadLetterId}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Empty(await db.DeadLetters.ToListAsync());
        }
    }

    [Fact]
    public async Task ReplayDeadLetter_MovesSelectedRowBackToQueue()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(databaseConnection);

        long deadLetterId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.EnsureCreatedAsync();

            var entity = new DeadLetterItem
            {
                AgentId = "jarvis",
                UserId = "u-1",
                Message = "retry me",
                Channel = (int)ChannelKind.Web,
                AttemptCount = 4,
                LastError = "boom",
                RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                FailedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            };

            db.DeadLetters.Add(entity);
            await db.SaveChangesAsync();
            deadLetterId = entity.Id;
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsync($"/api/route/dead-letters/{deadLetterId}/replay", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Empty(await db.DeadLetters.ToListAsync());
            var queueItem = Assert.Single(await db.QueueItems.ToListAsync());
            Assert.Equal("retry me", queueItem.Message);
            Assert.Equal(0, queueItem.AttemptCount);
        }
    }

    [Fact]
    public async Task DeleteDeadLetters_RemovesFilteredRows()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(databaseConnection);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.DeadLetters.AddRange(
                new DeadLetterItem
                {
                    AgentId = "jarvis",
                    UserId = "u-1",
                    Message = "dead-1",
                    Channel = (int)ChannelKind.Web,
                    AttemptCount = 1,
                    LastError = "boom",
                    RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-4),
                    FailedAt = DateTimeOffset.UtcNow.AddMinutes(-3)
                },
                new DeadLetterItem
                {
                    AgentId = "jarvis",
                    UserId = "u-2",
                    Message = "dead-2",
                    Channel = (int)ChannelKind.Web,
                    AttemptCount = 1,
                    LastError = "boom",
                    RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    FailedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                },
                new DeadLetterItem
                {
                    AgentId = "scribe",
                    UserId = "u-3",
                    Message = "keep-me",
                    Channel = (int)ChannelKind.Web,
                    AttemptCount = 1,
                    LastError = "boom",
                    RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    FailedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                });

            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.DeleteAsync("/api/route/dead-letters?agentId=jarvis");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            var rows = await db.DeadLetters.OrderBy(x => x.AgentId).ToListAsync();
            Assert.Single(rows);
            Assert.Equal("scribe", rows[0].AgentId);
        }
    }

    [Fact]
    public async Task RouteVaultFilesystemProbe_IsNotExposed()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        await using var factory = new RouteApiFactory(databaseConnection);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsJsonAsync("/api/route/vault/probe", new UserVaultProbeRequest("11111111-1111-4111-8111-111111111111"), JsonOptions);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

#if false // Superseded by Workspace UUID probe coverage.
    [Fact]
    public async Task ProbeVaultRoot_ReturnsFileError_ForFilePath()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var filePath = Path.Combine(Path.GetTempPath(), $"openparrot-vault-probe-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(filePath, "content");

        await using var factory = new RouteApiFactory(databaseConnection);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsJsonAsync("/api/route/vault/probe", new UserVaultProbeRequest(filePath), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<UserVaultProbeResult>(JsonOptions);
        Assert.NotNull(payload);
        Assert.False(payload!.Reachable);
        Assert.True(payload.Exists);
        Assert.False(payload.IsDirectory);
        Assert.Contains("file", payload.Error, StringComparison.OrdinalIgnoreCase);

        File.Delete(filePath);    }
#endif

    [Fact]
    public async Task ReplayDeadLetters_MovesFilteredRowsBackToQueue()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(databaseConnection);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.DeadLetters.AddRange(
                new DeadLetterItem
                {
                    AgentId = "jarvis",
                    UserId = "u-1",
                    Message = "replay-1",
                    Channel = (int)ChannelKind.Web,
                    AttemptCount = 2,
                    LastError = "boom",
                    RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-4),
                    FailedAt = DateTimeOffset.UtcNow.AddMinutes(-3)
                },
                new DeadLetterItem
                {
                    AgentId = "jarvis",
                    UserId = "u-2",
                    Message = "replay-2",
                    Channel = (int)ChannelKind.Web,
                    AttemptCount = 3,
                    LastError = "boom",
                    RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    FailedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                },
                new DeadLetterItem
                {
                    AgentId = "scribe",
                    UserId = "u-3",
                    Message = "keep-dead",
                    Channel = (int)ChannelKind.Web,
                    AttemptCount = 1,
                    LastError = "boom",
                    RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    FailedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                });

            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PostAsync("/api/route/dead-letters/replay?agentId=jarvis", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Equal(2, await db.QueueItems.CountAsync());
            var deadLetter = Assert.Single(await db.DeadLetters.ToListAsync());
            Assert.Equal("scribe", deadLetter.AgentId);
        }
    }

    [Fact]
    public async Task GetAgentTools_ReturnsAllowlistedTools_AndUnknownNames()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-route-tools-{Guid.NewGuid():N}");
        var agentsRoot = Path.Combine(root, "agents");
        Directory.CreateDirectory(Path.Combine(agentsRoot, "jarvis"));

        File.WriteAllText(Path.Combine(agentsRoot, "jarvis", "agent.json"), JsonSerializer.Serialize(new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "tooling",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow,
            ToolAllowlist: ["clock", "missing"],
            MaxToolIterations: 2), JsonOptions));

        await using var factory = new RouteApiFactory(databaseConnection, agentsRoot,
            extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:ToolAllowlist"] = "clock,missing"
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/jarvis/tools");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("clock", body, StringComparison.Ordinal);
        Assert.Contains("missing", body, StringComparison.Ordinal);
        Assert.DoesNotContain("weather\",\"description\":\"Read weather\"", body, StringComparison.Ordinal);

        Directory.Delete(root, recursive: true);    }

    [Fact]
    public async Task GetAgentTools_WithChannelFilter_ReturnsOnlyChannelAllowedTools_AndBlockedReasons()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-route-tools-{Guid.NewGuid():N}");
        var agentsRoot = Path.Combine(root, "agents");
        Directory.CreateDirectory(Path.Combine(agentsRoot, "jarvis"));

        File.WriteAllText(Path.Combine(agentsRoot, "jarvis", "agent.json"), JsonSerializer.Serialize(new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "tooling",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow,
            ToolAllowlist: ["clock", "web_fetch"],
            MaxToolIterations: 2), JsonOptions));

        await using var factory = new RouteApiFactory(databaseConnection, agentsRoot,
            extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:ToolAllowlist"] = "clock,web_fetch",
                ["OpenParrot:Tools:Policy:Channels:Telegram:AllowedRiskLevels"] = "low"
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/jarvis/tools?channel=Telegram");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"requestedChannel\":\"Telegram\"", body, StringComparison.Ordinal);
        Assert.Contains("clock", body, StringComparison.Ordinal);
        Assert.Contains("web_fetch", body, StringComparison.Ordinal);
        Assert.Contains("blocked for channel 'Telegram'", body, StringComparison.Ordinal);

        Directory.Delete(root, recursive: true);    }

    [Fact]
    public async Task GetAgentTools_UsesSettingsService_WhenConfigured()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        var settingsHttpFactory = new StubHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis/runtime")
            {
                return JsonResponse(HttpStatusCode.OK, new AgentRuntimeSettingsDocument(
                    Agent: new AgentConfiguration(
                        AgentId: "jarvis",
                        DisplayName: "Jarvis",
                        Description: "settings-backed",
                        Provider: LlmProviderKind.OpenAI,
                        Model: "gpt-5.4-mini",
                        UpdatedAt: DateTimeOffset.UtcNow,
                        ToolAllowlist: ["clock", "missing"],
                        MaxToolIterations: 4),
                    Workspace: new WorkspaceAgentSettingsRecord(string.Empty, DateTimeOffset.UtcNow),
                    MarkdownDocument: null,
                    Jobs: [],
                    Skills: [],
                    Tools:
                    [
                        new ToolRecord(
                            "clock",
                            new ToolDefinition("clock", "Read time", "{\"type\":\"object\"}", "builtin", 1000),
                            "{\"name\":\"clock\"}",
                            DateTimeOffset.UtcNow)
                    ]));
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/tools")
            {
                return JsonResponse(HttpStatusCode.OK, new ToolRecord[]
                {
                    new ToolRecord(
                        "clock",
                        new ToolDefinition("clock", "Read time", "{\"type\":\"object\"}", "builtin", 1000),
                        "{\"name\":\"clock\"}",
                        DateTimeOffset.UtcNow)
                });
            }

            return JsonResponse(HttpStatusCode.NotFound, new { error = "not found" });
        });

        await using var factory = new RouteApiFactory(databaseConnection, settingsBaseUrl: "http://openparrot-settings", sessionHttpClientFactory: settingsHttpFactory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/jarvis/tools");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("clock", body, StringComparison.Ordinal);
        Assert.Contains("missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetRun_ForwardsRunFromSession()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var run = new Run(
            RunId: "run-123",
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Status: RunStatus.Failed,
            CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-5),
            StartedAt: DateTimeOffset.UtcNow.AddMinutes(-4),
            CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-3),
            FailureReason: "tool failure",
            InputTokens: 120,
            OutputTokens: 50,
            EstimatedCost: 0.014m);

        await using var factory = new RouteApiFactory(
            databaseConnection,
            sessionHttpClientFactory: new StubHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, run)));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/runs/run-123");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<Run>(JsonOptions);
        Assert.NotNull(body);
        Assert.Equal(run.RunId, body!.RunId);
        Assert.Equal(run.FailureReason, body.FailureReason);
        Assert.Equal(run.InputTokens, body.InputTokens);
        Assert.Equal(run.OutputTokens, body.OutputTokens);
        Assert.Equal(run.EstimatedCost, body.EstimatedCost);
    }

    [Fact]
    public async Task GetRunSteps_ForwardsRunStepsFromSession()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var steps = new[]
        {
            new RunStep(
                StepId: "step-1",
                RunId: "run-123",
                StepOrder: 1,
                StepType: RunStepType.ModelRequest,
                Status: "completed",
                Name: "model-request",
                Input: "{}",
                Output: null,
                StartedAt: DateTimeOffset.UtcNow.AddMinutes(-5),
                CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-5)),
            new RunStep(
                StepId: "step-2",
                RunId: "run-123",
                StepOrder: 2,
                StepType: RunStepType.ToolCallFailed,
                Status: "failed",
                Name: "clock",
                Input: "{}",
                Output: null,
                StartedAt: DateTimeOffset.UtcNow.AddMinutes(-4),
                CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-4),
                Error: "Tool execution timed out.")
        };

        await using var factory = new RouteApiFactory(
            databaseConnection,
            sessionHttpClientFactory: new StubHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new CursorPage<RunStep>(steps))));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/runs/run-123/steps");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<CursorPage<RunStep>>(JsonOptions);
        Assert.NotNull(body);
        Assert.Equal(2, body!.Items.Count);
        Assert.Equal("clock", body.Items[1].Name);
        Assert.Equal("Tool execution timed out.", body.Items[1].Error);
    }

    [Fact]
    public async Task GetRunsByJob_ForwardsSummariesFromSession()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var summaries = new[]
        {
            new JobRunSummary(
                RunId: "run-123",
                AgentId: "jarvis",
                UserId: "u-1",
                Channel: ChannelKind.Schedule,
                Status: RunStatus.Completed,
                CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-3),
                StartedAt: DateTimeOffset.UtcNow.AddMinutes(-3),
                CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-2),
                FailureReason: null,
                JobId: "daily-weather",
                ResultSummary: "Sent digest",
                InputTokens: 120,
                OutputTokens: 50,
                EstimatedCost: 0.014m)
        };

        await using var factory = new RouteApiFactory(
            databaseConnection,
            sessionHttpClientFactory: new StubHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new CursorPage<JobRunSummary>(summaries))));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/runs/by-job/jarvis/daily-weather?limit=3");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await response.Content.ReadFromJsonAsync<CursorPage<JobRunSummary>>(JsonOptions);
        var body = page?.Items;
        Assert.NotNull(body);
        Assert.Single(body!);
        Assert.Equal("daily-weather", body[0].JobId);
        Assert.Equal("Sent digest", body[0].ResultSummary);
        Assert.Equal(120, body[0].InputTokens);
        Assert.Equal(50, body[0].OutputTokens);
        Assert.Equal(0.014m, body[0].EstimatedCost);
    }

    [Fact]
    public async Task GetRunsByAgent_ForwardsSummariesFromSession()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var summaries = new[]
        {
            new JobRunSummary(
                RunId: "run-123",
                AgentId: "jarvis",
                UserId: "u-1",
                Channel: ChannelKind.Schedule,
                Status: RunStatus.Completed,
                CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-3),
                StartedAt: DateTimeOffset.UtcNow.AddMinutes(-3),
                CompletedAt: DateTimeOffset.UtcNow.AddMinutes(-2),
                FailureReason: null,
                JobId: "daily-weather",
                ResultSummary: "Sent digest",
                InputTokens: 120,
                OutputTokens: 50,
                EstimatedCost: 0.014m)
        };

        await using var factory = new RouteApiFactory(
            databaseConnection,
            sessionHttpClientFactory: new StubHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, new CursorPage<JobRunSummary>(summaries))));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/runs/by-agent/jarvis?limit=10");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await response.Content.ReadFromJsonAsync<CursorPage<JobRunSummary>>(JsonOptions);
        var body = page?.Items;
        Assert.NotNull(body);
        Assert.Single(body!);
        Assert.Equal("jarvis", body[0].AgentId);
        Assert.Equal("Sent digest", body[0].ResultSummary);
        Assert.Equal(120, body[0].InputTokens);
        Assert.Equal(50, body[0].OutputTokens);
        Assert.Equal(0.014m, body[0].EstimatedCost);
    }

    [Fact]
    public async Task GetRun_ReturnsNotFound_WhenSessionDoesNotKnowRun()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(
            databaseConnection,
            sessionHttpClientFactory: new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/runs/missing-run");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetRun_RedactsRawSessionErrorBody_WhenSessionFails()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        const string leakedFragment = "secret-session-detail";

        await using var factory = new RouteApiFactory(
            databaseConnection,
            sessionHttpClientFactory: new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent($"{{\"error\":{{\"code\":502,\"message\":\"{leakedFragment}\"}}}}")
            }));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/runs/run-123");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("Session request failed", body, StringComparison.Ordinal);
        Assert.Contains("message=redacted", body, StringComparison.Ordinal);
        Assert.DoesNotContain(leakedFragment, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetDelegationStatus_ReturnsResolvedDelegationSummary()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(
            databaseConnection,
            sessionHttpClientFactory: new StubHttpClientFactory(request =>
            {
                if (request.RequestUri?.ToString() == "http://openparrot-session/api/runs/by-correlation/delegation-123")
                {
                    return JsonResponse(HttpStatusCode.OK, new Run(
                        RunId: "child-run-1",
                        AgentId: "scribe",
                        UserId: "u-1",
                        Channel: ChannelKind.App,
                        Status: RunStatus.Completed,
                        CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
                        StartedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
                        CompletedAt: DateTimeOffset.UtcNow,
                        CorrelationId: "delegation-123"));
                }

                if (request.RequestUri?.ToString() == "http://openparrot-session/api/runs/child-run-1/steps")
                {
                    return JsonResponse(HttpStatusCode.OK, new CursorPage<RunStep>([
                        new RunStep(
                            StepId: "step-1",
                            RunId: "child-run-1",
                            StepOrder: 1,
                            StepType: RunStepType.FinalResponseStored,
                            Status: "completed",
                            Name: "final-response",
                            Input: null,
                            Output: "Delegated answer",
                            StartedAt: DateTimeOffset.UtcNow,
                            CompletedAt: DateTimeOffset.UtcNow)
                    ]));
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/route/delegations/delegation-123");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<AgentDelegationStatusDocument>(JsonOptions);
        Assert.NotNull(body);
        Assert.Equal("completed", body!.Status);
        Assert.Equal("scribe", body.TargetAgentId);
        Assert.Equal("Delegated answer", body.FinalText);
    }

    [Fact]
    public async Task WorkflowTemplateUpsert_ValidatesAndPersistsOutputSelection()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(databaseConnection, extraSettings: new Dictionary<string, string?>
        {
            ["OpenParrot:Agents:owner-agent:DelegationAllowlist"] = "worker-agent"
        });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var missingFinalNodeResponse = await client.PutAsJsonAsync("/api/route/plan-templates/wf-missing-final", new
        {
            ownerUserId = "user-alice",
            ownerAgentId = "owner-agent",
            name = "Missing Final Node",
            description = "Description",
            outputNodeIds = Array.Empty<string>(),
            nodes = new[] { new DelegationPlanNodeSubmission("node-1", "worker-agent", "Do work") },
            layout = new[] { new DelegationPlanTemplateNodeLayout("node-1", 0, 0) }
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, missingFinalNodeResponse.StatusCode);
        Assert.Contains(DelegationPlanTemplateValidator.EmptyOutputNodesError, await missingFinalNodeResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/route/plan-templates/wf-missing-final")).StatusCode);

        var unknownFinalNodeResponse = await client.PutAsJsonAsync("/api/route/plan-templates/wf-unknown-final", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "owner-agent",
            "Unknown Final Node",
            "Description",
            "missing-node",
            [new DelegationPlanNodeSubmission("node-1", "worker-agent", "Do work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, unknownFinalNodeResponse.StatusCode);
        Assert.Contains(DelegationPlanTemplateValidator.UnknownFinalNodeError, await unknownFinalNodeResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/route/plan-templates/wf-unknown-final")).StatusCode);

        var invalidNodeNameResponse = await client.PutAsJsonAsync("/api/route/plan-templates/wf-invalid-node-name", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "owner-agent",
            "Invalid Node Name",
            "Description",
            "Research Notes",
            [new DelegationPlanNodeSubmission("Research Notes", "worker-agent", "Do work")],
            [new DelegationPlanTemplateNodeLayout("Research Notes", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, invalidNodeNameResponse.StatusCode);
        Assert.Contains(WorkflowNodeNameValidator.FormatError, await invalidNodeNameResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/route/plan-templates/wf-invalid-node-name")).StatusCode);

        var validResponse = await client.PutAsJsonAsync("/api/route/plan-templates/wf-valid", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "owner-agent",
            "Valid Workflow",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "worker-agent", "Do work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, validResponse.StatusCode);
        var stored = await validResponse.Content.ReadFromJsonAsync<DelegationPlanTemplateDocument>(JsonOptions);
        Assert.NotNull(stored);
        Assert.Equal("node-1", stored!.FinalNodeId);
        Assert.Equal(["node-1"], stored.OutputNodeIds);

        var multipleOutputResponse = await client.PutAsJsonAsync("/api/route/plan-templates/wf-multiple-outputs", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "owner-agent",
            "Multiple Outputs",
            "Description",
            null,
            [
                new DelegationPlanNodeSubmission("report", "worker-agent", "Write report"),
                new DelegationPlanNodeSubmission("dataset", "worker-agent", "Build dataset")
            ],
            OutputNodeIds: ["dataset", "report"]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, multipleOutputResponse.StatusCode);
        var multipleOutputs = await multipleOutputResponse.Content.ReadFromJsonAsync<DelegationPlanTemplateDocument>(JsonOptions);
        Assert.NotNull(multipleOutputs);
        Assert.Null(multipleOutputs!.FinalNodeId);
        Assert.Equal(["report", "dataset"], multipleOutputs.OutputNodeIds);

        var inferredOutputResponse = await client.PutAsJsonAsync("/api/route/plan-templates/wf-inferred-outputs", new
        {
            ownerUserId = "user-alice",
            ownerAgentId = "owner-agent",
            name = "Inferred Outputs",
            description = "Description",
            nodes = new[]
            {
                new DelegationPlanNodeSubmission("source", "worker-agent", "Prepare source"),
                new DelegationPlanNodeSubmission("report", "worker-agent", "Write report", DependsOn: ["source"]),
                new DelegationPlanNodeSubmission("dataset", "worker-agent", "Build dataset", DependsOn: ["source"])
            }
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, inferredOutputResponse.StatusCode);
        var inferredOutputs = await inferredOutputResponse.Content.ReadFromJsonAsync<DelegationPlanTemplateDocument>(JsonOptions);
        Assert.NotNull(inferredOutputs);
        Assert.Null(inferredOutputs!.FinalNodeId);
        Assert.Equal(["report", "dataset"], inferredOutputs.OutputNodeIds);
    }

    [Fact]
    public async Task WorkflowTemplateUpsert_RejectsTargetsOutsideOwnerAllowlist()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(databaseConnection, extraSettings: new Dictionary<string, string?>
        {
            ["OpenParrot:Agents:owner-agent:DelegationAllowlist"] = "worker-agent"
        });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var outsideAllowlistResponse = await client.PutAsJsonAsync("/api/route/plan-templates/wf-outside-allowlist", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "owner-agent",
            "Outside Allowlist",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "other-agent", "Do work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, outsideAllowlistResponse.StatusCode);
        Assert.Contains("not in the delegation allowlist", await outsideAllowlistResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/route/plan-templates/wf-outside-allowlist")).StatusCode);

        var selfDelegationResponse = await client.PutAsJsonAsync("/api/route/plan-templates/wf-self-delegation", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "owner-agent",
            "Self Delegation",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "owner-agent", "Do work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, selfDelegationResponse.StatusCode);
        Assert.Contains("Self-delegation is not allowed.", await selfDelegationResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/route/plan-templates/wf-self-delegation")).StatusCode);

        var allowedResponse = await client.PutAsJsonAsync("/api/route/plan-templates/wf-allowed", new DelegationPlanTemplateUpsertRequest(
            "user-alice",
            "owner-agent",
            "Allowed Workflow",
            "Description",
            "node-1",
            [new DelegationPlanNodeSubmission("node-1", "worker-agent", "Do work")],
            [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, allowedResponse.StatusCode);
    }

    [Fact]
    public async Task WorkflowTemplateRun_RejectsStaleTargets_ButReadsStillWork()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");

        await using var factory = new RouteApiFactory(
            databaseConnection,
            sessionHttpClientFactory: new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.Accepted)),
            extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:owner-agent:DelegationAllowlist"] = "worker-agent"
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        // Seed a template directly in the store, simulating one saved before the
        // allowlist rule existed (or whose owner allowlist has since shrunk).
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            await store.UpsertAsync(new DelegationPlanTemplateEntity
            {
                TemplateId = "wf-stale",
                OwnerUserId = "user-alice",
                OwnerAgentId = "owner-agent",
                Name = "Stale Workflow",
                Description = "Targets an agent no longer in the allowlist",
                FinalNodeId = "node-1",
                NodesJson = DelegationPlanTemplateStore.SerializeNodes(
                    [new DelegationPlanNodeSubmission("node-1", "stale-agent", "Do work")]),
                LayoutJson = DelegationPlanTemplateStore.SerializeLayout(
                    [new DelegationPlanTemplateNodeLayout("node-1", 0, 0)]),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            }, CancellationToken.None);
            await store.UpsertAsync(new DelegationPlanTemplateEntity
            {
                TemplateId = "wf-legacy-node-name",
                OwnerUserId = "user-alice",
                OwnerAgentId = "owner-agent",
                Name = "Legacy Node Name",
                Description = "Uses a node name saved before canonical names were required",
                FinalNodeId = "Research Notes",
                NodesJson = DelegationPlanTemplateStore.SerializeNodes(
                    [new DelegationPlanNodeSubmission("Research Notes", "worker-agent", "Do work")]),
                LayoutJson = DelegationPlanTemplateStore.SerializeLayout(
                    [new DelegationPlanTemplateNodeLayout("Research Notes", 0, 0)]),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            }, CancellationToken.None);
        }

        var runResponse = await client.PostAsJsonAsync("/api/route/plan-templates/wf-stale/run", new DelegationPlanTemplateRunRequest("user-alice"), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, runResponse.StatusCode);
        Assert.Contains("not in the delegation allowlist", await runResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var legacyNameRunResponse = await client.PostAsJsonAsync("/api/route/plan-templates/wf-legacy-node-name/run", new DelegationPlanTemplateRunRequest("user-alice"), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, legacyNameRunResponse.StatusCode);
        Assert.Contains(WorkflowNodeNameValidator.FormatError, await legacyNameRunResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/route/plan-templates/wf-legacy-node-name")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/route/plan-templates/wf-stale")).StatusCode);
        var missingScopeResponse = await client.GetAsync("/api/route/plan-templates/wf-stale/runs");
        Assert.Equal(HttpStatusCode.BadRequest, missingScopeResponse.StatusCode);
        Assert.Contains("ownerUserId is required", await missingScopeResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var emptyRunsResponse = await client.GetAsync("/api/route/plan-templates/wf-stale/runs?ownerUserId=user-alice");
        Assert.Equal(HttpStatusCode.OK, emptyRunsResponse.StatusCode);
        Assert.Empty((await emptyRunsResponse.Content.ReadFromJsonAsync<IReadOnlyList<DelegationPlanDocument>>(JsonOptions))!);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/route/plan-templates/wf-stale?ownerUserId=user-alice")).StatusCode);
    }

    [Fact]
    public async Task WorkflowTemplateRuns_AreScopedOrderedAndLimitedByOwnerUser()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        await using var factory = new RouteApiFactory(databaseConnection);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            foreach (var plan in new[]
            {
                new DelegationPlanEntity { PlanId = "alice-old", OwnerAgentId = "owner", OwnerUserId = "user-alice", Channel = (int)ChannelKind.App, Status = DelegationPlanStatus.Completed.ToString(), UserPromptSnapshot = "old", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2), TemplateId = "wf-shared" },
                new DelegationPlanEntity { PlanId = "alice-new", OwnerAgentId = "owner", OwnerUserId = "user-alice", Channel = (int)ChannelKind.App, Status = DelegationPlanStatus.Completed.ToString(), UserPromptSnapshot = "new", CreatedAt = DateTimeOffset.UtcNow, TemplateId = "wf-shared" },
                new DelegationPlanEntity { PlanId = "bob-run", OwnerAgentId = "owner", OwnerUserId = "user-bob", Channel = (int)ChannelKind.App, Status = DelegationPlanStatus.Completed.ToString(), UserPromptSnapshot = "bob", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(1), TemplateId = "wf-shared" }
            })
            {
                await store.CreatePlanAsync(plan, [], CancellationToken.None);
            }
        }

        var aliceResponse = await client.GetAsync("/api/route/plan-templates/wf-shared/runs?ownerUserId=user-alice&limit=1");
        Assert.Equal(HttpStatusCode.OK, aliceResponse.StatusCode);
        var aliceRuns = (await aliceResponse.Content.ReadFromJsonAsync<IReadOnlyList<DelegationPlanDocument>>(JsonOptions))!;
        Assert.Equal("alice-new", Assert.Single(aliceRuns).PlanId);

        var bobResponse = await client.GetAsync("/api/route/plan-templates/wf-shared/runs?ownerUserId=user-bob&limit=3");
        Assert.Equal(HttpStatusCode.OK, bobResponse.StatusCode);
        Assert.Equal("bob-run", Assert.Single((await bobResponse.Content.ReadFromJsonAsync<IReadOnlyList<DelegationPlanDocument>>(JsonOptions))!).PlanId);

        var emptyResponse = await client.GetAsync("/api/route/plan-templates/wf-shared/runs?ownerUserId=user-charlie");
        Assert.Equal(HttpStatusCode.OK, emptyResponse.StatusCode);
        Assert.Empty((await emptyResponse.Content.ReadFromJsonAsync<IReadOnlyList<DelegationPlanDocument>>(JsonOptions))!);
    }

    [Fact]
    public async Task WorkflowResultWorkspace_ReconcilesCompletedOwnerPlanOnRead()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-workflow-results-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceRoot);
        try
        {
            await using var factory = new RouteApiFactory(
                databaseConnection,
                extraSettings: new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
                },
                disableHostedServices: true);

            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                await store.CreatePlanAsync(new DelegationPlanEntity
                {
                    PlanId = "completed-plan",
                    OwnerAgentId = "owner",
                    OwnerUserId = "user-alice",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Completed.ToString(),
                    UserPromptSnapshot = "Create the result.",
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                    CompletedAt = DateTimeOffset.UtcNow
                }, [], CancellationToken.None);
            }

            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            var response = await client.GetAsync("/api/route/workflow-results/entries?userId=user-alice&path=mine");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var listing = await response.Content.ReadFromJsonAsync<WorkspaceDirectoryListing>(JsonOptions);
            var entry = Assert.Single(listing!.Entries);
            Assert.Equal("mine/completed-plan", entry.Path);
            var resultRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", "completed-plan");
            Assert.True(File.Exists(Path.Combine(resultRoot, "summary.md")));
            Assert.True(File.Exists(Path.Combine(resultRoot, "README.md")));
            Assert.False(Directory.Exists(Path.Combine(resultRoot, "nodes")));
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task WorkflowResultWorkspace_CompletedPlanMergesIndexedAndDurableNodeResults()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-completed-workflow-results-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceRoot);
        try
        {
            await using var factory = new RouteApiFactory(
                databaseConnection,
                extraSettings: new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
                },
                disableHostedServices: true);

            const string planId = "completed-results-plan";
            var durableResearchResponse = "BEGIN-" + new string('r', 2100) + "-DURABLE-END";
            using (var scope = factory.Services.CreateScope())
            {
                var completedAt = DateTimeOffset.UtcNow;
                var plan = new DelegationPlanEntity
                {
                    PlanId = planId,
                    OwnerAgentId = "owner",
                    OwnerUserId = "user-alice",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Completed.ToString(),
                    FinalNodeId = "final",
                    UserPromptSnapshot = "Create the result.",
                    CreatedAt = completedAt.AddMinutes(-1),
                    CompletedAt = completedAt
                };
                var researchNode = new DelegationNodeEntity
                {
                    PlanId = planId,
                    NodeId = "research",
                    TargetAgentId = "researcher",
                    Task = "Research",
                    DependsOnJson = "[]",
                    Status = DelegationNodeStatus.Completed.ToString(),
                    FinalText = durableResearchResponse,
                    CompletedAt = completedAt.AddSeconds(-2)
                };
                var finalNode = new DelegationNodeEntity
                {
                    PlanId = planId,
                    NodeId = "final",
                    TargetAgentId = "writer",
                    Task = "Write the final result",
                    DependsOnJson = "[\"research\"]",
                    Status = DelegationNodeStatus.Completed.ToString(),
                    FinalText = "Durable final row that must not override the indexed summary.",
                    CompletedAt = completedAt.AddSeconds(-1)
                };
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                await store.CreatePlanAsync(plan, [researchNode, finalNode], CancellationToken.None);

                var artifactStore = scope.ServiceProvider.GetRequiredService<IWorkflowArtifactStore>();
                await artifactStore.EnsurePlanInitializedAsync(plan, CancellationToken.None);
                await artifactStore.PrepareNodeAsync(plan, finalNode, [researchNode], CancellationToken.None);
                var finalOutput = Path.Combine(
                    workspaceRoot,
                    artifactStore.GetNodePaths(planId, finalNode.NodeId).OutputDirectoryWorkspacePath.Replace('/', Path.DirectorySeparatorChar));
                await File.WriteAllTextAsync(Path.Combine(finalOutput, "final-response.md"), "Authored final response.");
                await artifactStore.RecordNodeResultAsync(
                    plan,
                    finalNode,
                    DelegationNodeStatus.Completed,
                    "Indexed final summary.",
                    null,
                    finalNode.CompletedAt!.Value,
                    CancellationToken.None);
                await File.WriteAllTextAsync(Path.Combine(finalOutput, "late-note.md"), "Unindexed ordinary output.");

                if (!OperatingSystem.IsWindows())
                {
                    var outsideOutput = Path.Combine(workspaceRoot, "outside-workflow-output");
                    Directory.CreateDirectory(outsideOutput);
                    await File.WriteAllTextAsync(Path.Combine(outsideOutput, "secret.txt"), "Must not be published.");
                    Directory.CreateSymbolicLink(Path.Combine(finalOutput, "linked-external"), outsideOutput);

                    var manifestSnapshot = artifactStore.GetPlanSnapshot(planId);
                    var workspaceGuard = scope.ServiceProvider.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.IWorkspacePathGuard>();
                    using var rootedWorkspace = workspaceGuard.OpenWorkspace();
                    var manifest = JsonNode.Parse(await rootedWorkspace.ReadAllTextAsync(manifestSnapshot.ManifestWorkspacePath))!.AsObject();
                    var linkedWorkspacePath = $"data/route/workflow-runs/{planId}/nodes/final/outputs/linked-external/secret.txt";
                    manifest["artifacts"]!.AsArray().Add(JsonSerializer.SerializeToNode(new WorkflowArtifactDocument(
                        ArtifactId: "final/linked-external/secret.txt",
                        NodeId: "final",
                        Name: "secret.txt",
                        RelativePath: linkedWorkspacePath,
                        Ref: $"workflow://{planId}/nodes/final/outputs/linked-external/secret.txt",
                        WorkspacePath: linkedWorkspacePath,
                        MediaType: "text/plain",
                        SizeBytes: 22,
                        Sha256: "test-only",
                        UpdatedAt: completedAt), JsonOptions));
                    await rootedWorkspace.WriteAllTextAsync(
                        manifestSnapshot.ManifestWorkspacePath,
                        manifest.ToJsonString(JsonOptions),
                        overwrite: true);
                }
            }

            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            var response = await client.GetAsync("/api/route/workflow-results/entries?userId=user-alice&path=mine");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var listing = await response.Content.ReadFromJsonAsync<WorkspaceDirectoryListing>(JsonOptions);
            var entry = Assert.Single(listing!.Entries);
            Assert.Equal($"mine/{planId}", entry.Path);
            Assert.Equal(DelegationPlanStatus.Completed.ToString(), entry.Status);

            var resultRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", planId);
            var summary = (await File.ReadAllTextAsync(Path.Combine(resultRoot, "summary.md"))).TrimStart('\uFEFF');
            Assert.Contains("## research\n\nBEGIN-", summary, StringComparison.Ordinal);
            Assert.Contains("[truncated; read artifacts for full output]", summary, StringComparison.Ordinal);
            Assert.DoesNotContain("-DURABLE-END", summary, StringComparison.Ordinal);
            Assert.Contains("## final\n\nIndexed final summary.", summary, StringComparison.Ordinal);
            Assert.Equal(
                durableResearchResponse,
                (await File.ReadAllTextAsync(Path.Combine(resultRoot, "nodes", "research", "final-response.md"))).TrimStart('\uFEFF'));
            Assert.Equal(
                "Authored final response.",
                await File.ReadAllTextAsync(Path.Combine(resultRoot, "nodes", "final", "final-response.md")));
            Assert.Equal(
                "Unindexed ordinary output.",
                await File.ReadAllTextAsync(Path.Combine(resultRoot, "nodes", "final", "late-note.md")));
            Assert.False(File.Exists(Path.Combine(resultRoot, "README.md")));
            Assert.False(File.Exists(Path.Combine(resultRoot, "nodes", "final", "result.json")));
            Assert.False(File.Exists(Path.Combine(resultRoot, "nodes", "final", "input-manifest.json")));
            Assert.False(Directory.Exists(Path.Combine(resultRoot, "nodes", "final", "linked-external")));
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task WorkflowResultWorkspace_RepairsOnlyExactPublishedPlaceholdersAndPreservesPublicationState()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-workflow-result-repair-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceRoot);
        try
        {
            await using var factory = new RouteApiFactory(
                databaseConnection,
                extraSettings: new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
                },
                disableHostedServices: true);

            const string repairPlanId = "repairable-plan";
            const string emptyPlanId = "empty-published-plan";
            const string interruptedPlanId = "interrupted-repair-plan";
            DateTimeOffset? publishedBefore;
            DateTimeOffset? interruptedPublishedBefore;
            using (var scope = factory.Services.CreateScope())
            {
                var completedAt = DateTimeOffset.UtcNow;
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                await store.CreatePlanAsync(new DelegationPlanEntity
                {
                    PlanId = repairPlanId,
                    OwnerAgentId = "owner",
                    OwnerUserId = "user-alice",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Completed.ToString(),
                    UserPromptSnapshot = "Repair this result.",
                    CreatedAt = completedAt.AddMinutes(-2),
                    CompletedAt = completedAt.AddMinutes(-1)
                },
                [
                    new DelegationNodeEntity
                    {
                        PlanId = repairPlanId,
                        NodeId = "final",
                        TargetAgentId = "writer",
                        Task = "Finish",
                        DependsOnJson = "[]",
                        Status = DelegationNodeStatus.Completed.ToString(),
                        FinalText = "Recovered from the durable node row.",
                        CompletedAt = completedAt.AddMinutes(-1)
                    }
                ], CancellationToken.None);
                await store.CreatePlanAsync(new DelegationPlanEntity
                {
                    PlanId = emptyPlanId,
                    OwnerAgentId = "owner",
                    OwnerUserId = "user-alice",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Completed.ToString(),
                    UserPromptSnapshot = "Nothing recoverable.",
                    CreatedAt = completedAt.AddMinutes(-4),
                    CompletedAt = completedAt.AddMinutes(-3)
                }, [], CancellationToken.None);
                await store.CreatePlanAsync(new DelegationPlanEntity
                {
                    PlanId = interruptedPlanId,
                    OwnerAgentId = "owner",
                    OwnerUserId = "user-alice",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Completed.ToString(),
                    UserPromptSnapshot = "Resume an interrupted repair.",
                    CreatedAt = completedAt.AddMinutes(-6),
                    CompletedAt = completedAt.AddMinutes(-5)
                },
                [
                    new DelegationNodeEntity
                    {
                        PlanId = interruptedPlanId,
                        NodeId = "final",
                        TargetAgentId = "writer",
                        Task = "Finish",
                        DependsOnJson = "[]",
                        Status = DelegationNodeStatus.Completed.ToString(),
                        FinalText = "Recovered after the interrupted directory swap.",
                        CompletedAt = completedAt.AddMinutes(-5)
                    }
                ], CancellationToken.None);

                var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
                db.WorkflowResultPublications.AddRange(
                    new WorkflowResultPublicationEntity
                    {
                        PlanId = repairPlanId,
                        OwnerUserId = "user-alice",
                        WorkflowName = "Repairable workflow",
                        Status = DelegationPlanStatus.Completed.ToString(),
                        CreatedAt = completedAt.AddMinutes(-2),
                        CompletedAt = completedAt.AddMinutes(-1),
                        PublishedAt = completedAt
                    },
                    new WorkflowResultPublicationEntity
                    {
                        PlanId = emptyPlanId,
                        OwnerUserId = "user-alice",
                        WorkflowName = "Empty workflow",
                        Status = DelegationPlanStatus.Completed.ToString(),
                        CreatedAt = completedAt.AddMinutes(-4),
                        CompletedAt = completedAt.AddMinutes(-3),
                        PublishedAt = completedAt.AddMinutes(-2)
                    },
                    new WorkflowResultPublicationEntity
                    {
                        PlanId = interruptedPlanId,
                        OwnerUserId = "user-alice",
                        WorkflowName = "Interrupted repair workflow",
                        Status = DelegationPlanStatus.Completed.ToString(),
                        CreatedAt = completedAt.AddMinutes(-6),
                        CompletedAt = completedAt.AddMinutes(-5),
                        PublishedAt = completedAt.AddMinutes(-4)
                    });
                db.WorkflowResultShares.Add(new WorkflowResultShareEntity
                {
                    PlanId = repairPlanId,
                    GranteeUserId = "user-bob",
                    CreatedAt = completedAt
                });
                await db.SaveChangesAsync();
                publishedBefore = await db.WorkflowResultPublications.AsNoTracking()
                    .Where(publication => publication.PlanId == repairPlanId)
                    .Select(publication => publication.PublishedAt)
                    .SingleAsync();
                interruptedPublishedBefore = await db.WorkflowResultPublications.AsNoTracking()
                    .Where(publication => publication.PlanId == interruptedPlanId)
                    .Select(publication => publication.PublishedAt)
                    .SingleAsync();
            }

            const string legacyReadme = "# Workflow result\n\nNo output files were available when this legacy run was published. The transient execution artifacts may already have expired.\n";
            foreach (var planId in new[] { repairPlanId, emptyPlanId, interruptedPlanId })
            {
                var root = Path.Combine(workspaceRoot, "data", "route", "workflow-results", planId);
                Directory.CreateDirectory(root);
                await File.WriteAllTextAsync(Path.Combine(root, "README.md"), legacyReadme, Encoding.UTF8);
                await File.WriteAllTextAsync(
                    Path.Combine(root, "summary.md"),
                    planId == repairPlanId
                        ? "# Workflow result\r\n\r\nStatus: Completed"
                        : "# Workflow result\n\nStatus: **Completed**\n\n",
                    Encoding.UTF8);
            }
            var interruptedRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", interruptedPlanId);
            var interruptedBackup = interruptedRoot + ".backup-interrupted-test";
            Directory.Move(interruptedRoot, interruptedBackup);

            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            var emptyResponse = await client.GetAsync(
                $"/api/route/workflow-results/entries?userId=user-alice&path=mine/{emptyPlanId}");
            Assert.Equal(HttpStatusCode.OK, emptyResponse.StatusCode);
            var emptyRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", emptyPlanId);
            Assert.Equal(legacyReadme, (await File.ReadAllTextAsync(Path.Combine(emptyRoot, "README.md"))).TrimStart('\uFEFF'));
            Assert.False(Directory.Exists(Path.Combine(emptyRoot, "nodes")));

            var previewResponse = await client.GetAsync(
                $"/api/route/workflow-results/preview?userId=user-bob&path=shared/{repairPlanId}/summary.md");
            Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
            var preview = await previewResponse.Content.ReadFromJsonAsync<WorkspaceFilePreview>(JsonOptions);
            Assert.Contains("## final\n\nRecovered from the durable node row.", preview!.Text!, StringComparison.Ordinal);

            var repairedRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", repairPlanId);
            Assert.False(File.Exists(Path.Combine(repairedRoot, "README.md")));
            Assert.Equal(
                "Recovered from the durable node row.",
                (await File.ReadAllTextAsync(Path.Combine(repairedRoot, "nodes", "final", "final-response.md"))).TrimStart('\uFEFF'));

            var interruptedPreviewResponse = await client.GetAsync(
                $"/api/route/workflow-results/preview?userId=user-alice&path=mine/{interruptedPlanId}/summary.md");
            Assert.Equal(HttpStatusCode.OK, interruptedPreviewResponse.StatusCode);
            var interruptedPreview = await interruptedPreviewResponse.Content.ReadFromJsonAsync<WorkspaceFilePreview>(JsonOptions);
            Assert.Contains("Recovered after the interrupted directory swap.", interruptedPreview!.Text!, StringComparison.Ordinal);
            Assert.False(Directory.Exists(interruptedBackup));
            Assert.Equal(
                "Recovered after the interrupted directory swap.",
                (await File.ReadAllTextAsync(Path.Combine(interruptedRoot, "nodes", "final", "final-response.md"))).TrimStart('\uFEFF'));

            using var verificationScope = factory.Services.CreateScope();
            var verificationDb = verificationScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Equal(
                publishedBefore,
                await verificationDb.WorkflowResultPublications.AsNoTracking()
                    .Where(publication => publication.PlanId == repairPlanId)
                    .Select(publication => publication.PublishedAt)
                    .SingleAsync());
            Assert.Equal(
                interruptedPublishedBefore,
                await verificationDb.WorkflowResultPublications.AsNoTracking()
                    .Where(publication => publication.PlanId == interruptedPlanId)
                    .Select(publication => publication.PublishedAt)
                    .SingleAsync());
            Assert.True(await verificationDb.WorkflowResultShares.AsNoTracking()
                .AnyAsync(share => share.PlanId == repairPlanId && share.GranteeUserId == "user-bob"));
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task WorkflowResultWorkspace_DeleteWaitsForRepairAndRemovesTheRepairedSnapshot()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-workflow-result-delete-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceRoot);
        using var artifactGate = new BlockingArtifactGate();
        try
        {
            await using var factory = new RouteApiFactory(
                databaseConnection,
                extraSettings: new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
                },
                disableHostedServices: true,
                configureTestServices: services =>
                {
                    services.RemoveAll<IWorkflowArtifactStore>();
                    services.AddSingleton<IWorkflowArtifactStore>(provider => new BlockingWorkflowArtifactStore(
                        new WorkflowArtifactStore(provider.GetRequiredService<IWorkspacePathGuard>()),
                        artifactGate));
                });

            const string planId = "repair-delete-plan";
            using (var scope = factory.Services.CreateScope())
            {
                var completedAt = DateTimeOffset.UtcNow;
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                await store.CreatePlanAsync(new DelegationPlanEntity
                {
                    PlanId = planId,
                    OwnerAgentId = "owner",
                    OwnerUserId = "user-alice",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Completed.ToString(),
                    UserPromptSnapshot = "Repair and then delete.",
                    CreatedAt = completedAt.AddMinutes(-1),
                    CompletedAt = completedAt
                },
                [
                    new DelegationNodeEntity
                    {
                        PlanId = planId,
                        NodeId = "final",
                        TargetAgentId = "writer",
                        Task = "Finish",
                        DependsOnJson = "[]",
                        Status = DelegationNodeStatus.Completed.ToString(),
                        FinalText = "Recovered before deletion.",
                        CompletedAt = completedAt
                    }
                ], CancellationToken.None);

                var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
                db.WorkflowResultPublications.Add(new WorkflowResultPublicationEntity
                {
                    PlanId = planId,
                    OwnerUserId = "user-alice",
                    WorkflowName = "Repair and delete workflow",
                    Status = DelegationPlanStatus.Completed.ToString(),
                    CreatedAt = completedAt.AddMinutes(-1),
                    CompletedAt = completedAt,
                    PublishedAt = completedAt
                });
                db.WorkflowResultShares.Add(new WorkflowResultShareEntity
                {
                    PlanId = planId,
                    GranteeUserId = "user-bob",
                    CreatedAt = completedAt
                });
                await db.SaveChangesAsync();
            }

            const string legacyReadme = "# Workflow result\n\nNo output files were available when this legacy run was published. The transient execution artifacts may already have expired.\n";
            var resultRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", planId);
            Directory.CreateDirectory(resultRoot);
            await File.WriteAllTextAsync(Path.Combine(resultRoot, "README.md"), legacyReadme, Encoding.UTF8);
            await File.WriteAllTextAsync(
                Path.Combine(resultRoot, "summary.md"),
                "# Workflow result\n\nStatus: **Completed**\n\n",
                Encoding.UTF8);

            var results = factory.Services.GetRequiredService<IWorkflowResultStore>();
            var repairTask = Task.Run(() => results.PublishAsync(planId, CancellationToken.None));
            await artifactGate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var deleteTask = results.DeleteAsync(planId, "user-alice", CancellationToken.None);
            try
            {
                await Task.Delay(100);
                Assert.False(deleteTask.IsCompleted);
            }
            finally
            {
                artifactGate.Release();
            }

            await repairTask;
            Assert.True(await deleteTask);
            Assert.False(Directory.Exists(resultRoot));

            using var verificationScope = factory.Services.CreateScope();
            var verificationDb = verificationScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.NotNull(await verificationDb.WorkflowResultPublications.AsNoTracking()
                .Where(publication => publication.PlanId == planId)
                .Select(publication => publication.DeletedAt)
                .SingleAsync());
            Assert.False(await verificationDb.WorkflowResultShares.AsNoTracking()
                .AnyAsync(share => share.PlanId == planId));
        }
        finally
        {
            artifactGate.Release();
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task WorkflowResultWorkspace_DoesNotRewriteHealthyPublishedSnapshot()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-healthy-workflow-result-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceRoot);
        try
        {
            await using var factory = new RouteApiFactory(
                databaseConnection,
                extraSettings: new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
                },
                disableHostedServices: true);

            const string planId = "healthy-published-plan";
            DateTimeOffset? publishedBefore;
            using (var scope = factory.Services.CreateScope())
            {
                var completedAt = DateTimeOffset.UtcNow;
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                await store.CreatePlanAsync(new DelegationPlanEntity
                {
                    PlanId = planId,
                    OwnerAgentId = "owner",
                    OwnerUserId = "user-alice",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Completed.ToString(),
                    UserPromptSnapshot = "Keep the published result.",
                    CreatedAt = completedAt.AddMinutes(-1),
                    CompletedAt = completedAt
                },
                [
                    new DelegationNodeEntity
                    {
                        PlanId = planId,
                        NodeId = "final",
                        TargetAgentId = "writer",
                        Task = "Finish",
                        DependsOnJson = "[]",
                        Status = DelegationNodeStatus.Completed.ToString(),
                        FinalText = "A newer durable value must not replace the snapshot.",
                        CompletedAt = completedAt
                    }
                ], CancellationToken.None);

                var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
                db.WorkflowResultPublications.Add(new WorkflowResultPublicationEntity
                {
                    PlanId = planId,
                    OwnerUserId = "user-alice",
                    WorkflowName = "Healthy workflow",
                    Status = DelegationPlanStatus.Completed.ToString(),
                    CreatedAt = completedAt.AddMinutes(-1),
                    CompletedAt = completedAt,
                    PublishedAt = completedAt
                });
                await db.SaveChangesAsync();
                publishedBefore = await db.WorkflowResultPublications.AsNoTracking()
                    .Where(publication => publication.PlanId == planId)
                    .Select(publication => publication.PublishedAt)
                    .SingleAsync();
            }

            const string publishedSummary = "# Workflow result\n\nStatus: **Completed**\n\n## final\n\nOriginal immutable result.\n\n";
            var resultRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", planId);
            var nodeRoot = Path.Combine(resultRoot, "nodes", "final");
            Directory.CreateDirectory(nodeRoot);
            await File.WriteAllTextAsync(Path.Combine(resultRoot, "summary.md"), publishedSummary, Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(nodeRoot, "final-response.md"), "Original immutable result.");

            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            var response = await client.GetAsync(
                $"/api/route/workflow-results/preview?userId=user-alice&path=mine/{planId}/summary.md");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var preview = await response.Content.ReadFromJsonAsync<WorkspaceFilePreview>(JsonOptions);
            Assert.Equal(publishedSummary, preview!.Text!.TrimStart('\uFEFF'));
            Assert.Equal("Original immutable result.", await File.ReadAllTextAsync(Path.Combine(nodeRoot, "final-response.md")));

            using var verificationScope = factory.Services.CreateScope();
            var verificationDb = verificationScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Equal(
                publishedBefore,
                await verificationDb.WorkflowResultPublications.AsNoTracking()
                    .Where(publication => publication.PlanId == planId)
                    .Select(publication => publication.PublishedAt)
                    .SingleAsync());
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task WorkflowResultWorkspace_DoesNotApplyCompletedNodeRecoveryToCancelledPlan()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-cancelled-workflow-result-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceRoot);
        try
        {
            await using var factory = new RouteApiFactory(
                databaseConnection,
                extraSettings: new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
                },
                disableHostedServices: true);

            const string planId = "cancelled-plan";
            using (var scope = factory.Services.CreateScope())
            {
                var completedAt = DateTimeOffset.UtcNow;
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                await store.CreatePlanAsync(new DelegationPlanEntity
                {
                    PlanId = planId,
                    OwnerAgentId = "owner",
                    OwnerUserId = "user-alice",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Cancelled.ToString(),
                    UserPromptSnapshot = "Cancel after partial work.",
                    CreatedAt = completedAt.AddMinutes(-1),
                    CompletedAt = completedAt,
                    FailureReason = "Cancelled by user."
                },
                [
                    new DelegationNodeEntity
                    {
                        PlanId = planId,
                        NodeId = "completed-before-cancel",
                        TargetAgentId = "researcher",
                        Task = "Research",
                        DependsOnJson = "[]",
                        Status = DelegationNodeStatus.Completed.ToString(),
                        FinalText = "Database-only work from before cancellation.",
                        CompletedAt = completedAt.AddSeconds(-1)
                    }
                ], CancellationToken.None);

                var artifactStore = scope.ServiceProvider.GetRequiredService<IWorkflowArtifactStore>();
                var output = Path.Combine(
                    workspaceRoot,
                    artifactStore.GetNodePaths(planId, "completed-before-cancel").OutputDirectoryWorkspacePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(output);
                await File.WriteAllTextAsync(Path.Combine(output, "unindexed.txt"), "Unindexed pre-cancellation output.");
            }

            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            var response = await client.GetAsync("/api/route/workflow-results/entries?userId=user-alice&path=mine");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var listing = await response.Content.ReadFromJsonAsync<WorkspaceDirectoryListing>(JsonOptions);
            var entry = Assert.Single(listing!.Entries);
            Assert.Equal(DelegationPlanStatus.Cancelled.ToString(), entry.Status);
            var resultRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", planId);
            Assert.True(File.Exists(Path.Combine(resultRoot, "README.md")));
            Assert.False(Directory.Exists(Path.Combine(resultRoot, "nodes")));
            Assert.Equal(
                "# Workflow result\n\nStatus: **Cancelled**\n\n",
                (await File.ReadAllTextAsync(Path.Combine(resultRoot, "summary.md"))).TrimStart('\uFEFF'));
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task WorkflowResultWorkspace_FailedPlanRecoversNodeResultsWithoutArtifactManifest()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-failed-workflow-results-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceRoot);
        try
        {
            await using var factory = new RouteApiFactory(
                databaseConnection,
                extraSettings: new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
                },
                disableHostedServices: true);

            const string planId = "failed-plan";
            using (var scope = factory.Services.CreateScope())
            {
                var completedAt = DateTimeOffset.UtcNow;
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                await store.CreatePlanAsync(new DelegationPlanEntity
                {
                    PlanId = planId,
                    OwnerAgentId = "owner",
                    OwnerUserId = "user-alice",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Failed.ToString(),
                    UserPromptSnapshot = "Produce partial results.",
                    CreatedAt = completedAt.AddMinutes(-1),
                    CompletedAt = completedAt,
                    FailureReason = "One or more plan nodes failed or were skipped."
                },
                [
                    new DelegationNodeEntity
                    {
                        PlanId = planId,
                        NodeId = "completed",
                        TargetAgentId = "researcher",
                        Task = "Research",
                        DependsOnJson = "[]",
                        Status = DelegationNodeStatus.Completed.ToString(),
                        FinalText = "Recovered completed-node response.",
                        CompletedAt = completedAt.AddSeconds(-2)
                    },
                    new DelegationNodeEntity
                    {
                        PlanId = planId,
                        NodeId = "failed",
                        TargetAgentId = "writer",
                        Task = "Write",
                        DependsOnJson = "[]",
                        Status = DelegationNodeStatus.Failed.ToString(),
                        FinalText = "Database partial response that must not replace an authored file.",
                        FailureReason = "boom",
                        CompletedAt = completedAt.AddSeconds(-1)
                    },
                    new DelegationNodeEntity
                    {
                        PlanId = planId,
                        NodeId = "skipped",
                        TargetAgentId = "reviewer",
                        Task = "Review",
                        DependsOnJson = "[]",
                        Status = DelegationNodeStatus.Skipped.ToString(),
                        FailureReason = "Upstream node failed.",
                        CompletedAt = completedAt
                    }
                ], CancellationToken.None);

                var artifactStore = scope.ServiceProvider.GetRequiredService<IWorkflowArtifactStore>();
                var completedOutput = Path.Combine(
                    workspaceRoot,
                    artifactStore.GetNodePaths(planId, "completed").OutputDirectoryWorkspacePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(completedOutput);
                await File.WriteAllTextAsync(Path.Combine(completedOutput, "notes.txt"), "Recovered ordinary output.");
                await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(completedOutput)!, "result.json"), "private lifecycle metadata");

                var failedOutput = Path.Combine(
                    workspaceRoot,
                    artifactStore.GetNodePaths(planId, "failed").OutputDirectoryWorkspacePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(failedOutput);
                await File.WriteAllTextAsync(Path.Combine(failedOutput, "final-response.md"), "Authored partial response.");
            }

            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            var response = await client.GetAsync("/api/route/workflow-results/entries?userId=user-alice&path=mine");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var listing = await response.Content.ReadFromJsonAsync<WorkspaceDirectoryListing>(JsonOptions);
            var entry = Assert.Single(listing!.Entries);
            Assert.Equal($"mine/{planId}", entry.Path);
            Assert.Equal(DelegationPlanStatus.Failed.ToString(), entry.Status);

            var resultRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", planId);
            Assert.Equal(
                "Recovered completed-node response.",
                (await File.ReadAllTextAsync(Path.Combine(resultRoot, "nodes", "completed", "final-response.md"))).TrimStart('\uFEFF'));
            Assert.Equal(
                "Recovered ordinary output.",
                await File.ReadAllTextAsync(Path.Combine(resultRoot, "nodes", "completed", "notes.txt")));
            Assert.Equal(
                "Authored partial response.",
                await File.ReadAllTextAsync(Path.Combine(resultRoot, "nodes", "failed", "final-response.md")));
            Assert.False(Directory.Exists(Path.Combine(resultRoot, "nodes", "skipped")));
            Assert.False(File.Exists(Path.Combine(resultRoot, "nodes", "completed", "result.json")));
            Assert.False(File.Exists(Path.Combine(resultRoot, "README.md")));
            var summary = (await File.ReadAllTextAsync(Path.Combine(resultRoot, "summary.md"))).TrimStart('\uFEFF');
            Assert.Contains("## completed\n\nRecovered completed-node response.", summary, StringComparison.Ordinal);
            Assert.Contains(
                "## failed\n\nDatabase partial response that must not replace an authored file.",
                summary,
                StringComparison.Ordinal);

            var previewResponse = await client.GetAsync(
                $"/api/route/workflow-results/preview?userId=user-alice&path=mine/{planId}/nodes/completed/final-response.md");
            Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
            var preview = await previewResponse.Content.ReadFromJsonAsync<WorkspaceFilePreview>(JsonOptions);
            Assert.Equal("Recovered completed-node response.", preview!.Text!.TrimStart('\uFEFF'));
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task WorkflowResultWorkspace_SharedCurationUsesVersionsAndStagesAnIsolatedRunInput()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-api");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-editable-workflow-results-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceRoot);
        try
        {
            await using var factory = new RouteApiFactory(databaseConnection, extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
            }, disableHostedServices: true);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
                db.WorkflowResultPublications.Add(new WorkflowResultPublicationEntity
                {
                    PlanId = "curated-source",
                    OwnerUserId = "user-alice",
                    WorkflowName = "Curated source",
                    Status = DelegationPlanStatus.Completed.ToString(),
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                    PublishedAt = DateTimeOffset.UtcNow
                });
                db.WorkflowResultPublications.Add(new WorkflowResultPublicationEntity
                {
                    PlanId = "other-source",
                    OwnerUserId = "user-alice",
                    WorkflowName = "Other source",
                    Status = DelegationPlanStatus.Completed.ToString(),
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                    PublishedAt = DateTimeOffset.UtcNow
                });
                db.WorkflowResultShares.Add(new WorkflowResultShareEntity
                {
                    PlanId = "curated-source",
                    GranteeUserId = "user-bob",
                    CreatedAt = DateTimeOffset.UtcNow
                });
                db.WorkflowResultShares.Add(new WorkflowResultShareEntity
                {
                    PlanId = "other-source",
                    GranteeUserId = "user-bob",
                    CreatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }
            var resultRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", "curated-source");
            var otherResultRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-results", "other-source");
            Directory.CreateDirectory(Path.Combine(resultRoot, "empty-folder"));
            Directory.CreateDirectory(otherResultRoot);
            await File.WriteAllTextAsync(Path.Combine(resultRoot, "summary.md"), "# Original");
            await File.WriteAllTextAsync(Path.Combine(resultRoot, "notes.md"), "first");
            await File.WriteAllBytesAsync(Path.Combine(resultRoot, "asset.bin"), [0, 1, 2, 3]);
            await File.WriteAllTextAsync(Path.Combine(otherResultRoot, "summary.md"), "# Other");

            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            var searchResponse = await client.GetFromJsonAsync<WorkspaceSearchResponse>(
                "/api/route/workflow-results/search?userId=user-bob&query=first&path=shared/curated-source", JsonOptions);
            Assert.NotEmpty(searchResponse!.Results);
            Assert.All(searchResponse.Results, result => Assert.StartsWith("shared/curated-source/", result.Path, StringComparison.Ordinal));
            var previewResponse = await client.GetAsync("/api/route/workflow-results/preview?userId=user-bob&path=shared/curated-source/notes.md");
            var previewBody = await previewResponse.Content.ReadAsStringAsync();
            Assert.True(previewResponse.StatusCode == HttpStatusCode.OK, $"{previewResponse.StatusCode}: {previewBody}");
            Assert.StartsWith("{", previewBody, StringComparison.Ordinal);
            var preview = JsonSerializer.Deserialize<WorkspaceFilePreview>(previewBody, JsonOptions);
            Assert.False(string.IsNullOrWhiteSpace(preview!.Version));

            var saveResponse = await client.PutAsJsonAsync(
                "/api/route/workflow-results/files?userId=user-bob",
                new WorkspaceFileSaveRequest("shared/curated-source/notes.md", "curated", preview.Version), JsonOptions);
            Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);
            var saved = await saveResponse.Content.ReadFromJsonAsync<WorkspaceFilePreview>(JsonOptions);
            Assert.Equal("curated", await File.ReadAllTextAsync(Path.Combine(resultRoot, "notes.md")));

            var staleResponse = await client.PutAsJsonAsync(
                "/api/route/workflow-results/files?userId=user-bob",
                new WorkspaceFileSaveRequest("shared/curated-source/notes.md", "lost update", preview.Version), JsonOptions);
            Assert.Equal(HttpStatusCode.Conflict, staleResponse.StatusCode);
            Assert.Equal("curated", await File.ReadAllTextAsync(Path.Combine(resultRoot, "notes.md")));

            var unauthorized = await client.PutAsJsonAsync(
                "/api/route/workflow-results/files?userId=user-charlie",
                new WorkspaceFileSaveRequest("shared/curated-source/notes.md", "no", saved!.Version), JsonOptions);
            Assert.Equal(HttpStatusCode.NotFound, unauthorized.StatusCode);

            var stableSummary = await client.PatchAsJsonAsync(
                "/api/route/workflow-results/entries?userId=user-bob",
                new WorkspaceEntryRenameRequest("shared/curated-source/summary.md", "renamed.md"), JsonOptions);
            Assert.Equal(HttpStatusCode.BadRequest, stableSummary.StatusCode);

            var structuralCreate = await client.PostAsJsonAsync(
                "/api/route/workflow-results/folders?userId=user-bob",
                new WorkspaceFolderCreateRequest("shared", "not-allowed"), JsonOptions);
            Assert.Equal(HttpStatusCode.NotFound, structuralCreate.StatusCode);
            var traversalCreate = await client.PostAsJsonAsync(
                "/api/route/workflow-results/folders?userId=user-bob",
                new WorkspaceFolderCreateRequest("shared/curated-source/../other-source", "escaped"), JsonOptions);
            Assert.Equal(HttpStatusCode.BadRequest, traversalCreate.StatusCode);

            var folderResponse = await client.PostAsJsonAsync(
                "/api/route/workflow-results/folders?userId=user-bob",
                new WorkspaceFolderCreateRequest("shared/curated-source", "curation"), JsonOptions);
            Assert.Equal(HttpStatusCode.OK, folderResponse.StatusCode);
            var childResponse = await client.PostAsJsonAsync(
                "/api/route/workflow-results/folders?userId=user-bob",
                new WorkspaceFolderCreateRequest("shared/curated-source/curation", "child"), JsonOptions);
            Assert.Equal(HttpStatusCode.OK, childResponse.StatusCode);
            var descendantMove = await client.PostAsJsonAsync(
                "/api/route/workflow-results/entries/move?userId=user-bob",
                new WorkspaceEntryMoveRequest("shared/curated-source/curation", "shared/curated-source/curation/child"), JsonOptions);
            Assert.Equal(HttpStatusCode.BadRequest, descendantMove.StatusCode);

            byte[] drawingBytes = [0xff, 0xfe, 0, 0x80, 13, 10];
            await File.WriteAllBytesAsync(Path.Combine(resultRoot, "drawing.excalidraw"), drawingBytes);
            var drawingPreview = await client.GetFromJsonAsync<WorkspaceFilePreview>(
                "/api/route/workflow-results/preview?userId=user-bob&path=shared/curated-source/drawing.excalidraw", JsonOptions);
            Assert.Null(drawingPreview!.Text);
            using var download = await client.GetAsync("/api/route/workflow-results/download?userId=user-bob&path=shared/curated-source/drawing.excalidraw");
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("application/octet-stream", download.Content.Headers.ContentType!.MediaType);
            Assert.Contains("drawing.excalidraw", download.Content.Headers.ContentDisposition!.ToString());
            Assert.Equal(drawingBytes, await download.Content.ReadAsByteArrayAsync());
            foreach (var blockedPath in new[] { "shared/curated-source/../other-source/summary.md", "shared/curated-source/.openparrot-project-owner.json" })
            {
                using var blocked = await client.GetAsync("/api/route/workflow-results/download?userId=user-charlie&path=" + Uri.EscapeDataString(blockedPath));
                Assert.Equal(HttpStatusCode.NotFound, blocked.StatusCode);
            }
            using var unshared = await client.GetAsync("/api/route/workflow-results/download?userId=user-charlie&path=shared/curated-source/drawing.excalidraw");
            Assert.Equal(HttpStatusCode.NotFound, unshared.StatusCode);
            var resultStore = factory.Services.GetRequiredService<IWorkflowResultStore>();
            Assert.True(await resultStore.RevokeAsync("curated-source", "user-alice", "user-bob", CancellationToken.None));
            using (var revoked = await client.GetAsync("/api/route/workflow-results/download?userId=user-bob&path=shared/curated-source/drawing.excalidraw"))
                Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
            Assert.True(await resultStore.GrantAsync("curated-source", "user-alice", "user-bob", CancellationToken.None));
            var largePath = Path.Combine(resultRoot, "large.bin");
            using (var large = File.Create(largePath)) large.SetLength(10 * 1024 * 1024 + 1);
            using (var large = await client.GetAsync("/api/route/workflow-results/download?userId=user-bob&path=shared/curated-source/large.bin"))
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
            File.Delete(largePath);
            var linkPath = Path.Combine(resultRoot, "escape.bin");
            File.CreateSymbolicLink(linkPath, Path.Combine(otherResultRoot, "summary.md"));
            using (var escaped = await client.GetAsync("/api/route/workflow-results/download?userId=user-bob&path=shared/curated-source/escape.bin"))
                Assert.Equal(HttpStatusCode.NotFound, escaped.StatusCode);
            File.Delete(linkPath);
            foreach (var kind in new[] { "canvas", "excalidraw" })
            {
                using var removed = await client.PostAsJsonAsync("/api/route/workflow-results/files?userId=user-bob",
                    new WorkspaceFileCreateRequest("shared/curated-source", "removed", null, kind), JsonOptions);
                Assert.Equal(HttpStatusCode.BadRequest, removed.StatusCode);
                Assert.False(File.Exists(Path.Combine(resultRoot, "removed.md")));
            }

            var binaryPreview = await client.GetFromJsonAsync<WorkspaceFilePreview>(
                "/api/route/workflow-results/preview?userId=user-bob&path=shared/curated-source/asset.bin", JsonOptions);
            Assert.Null(binaryPreview!.Text);
            var binarySave = await client.PutAsJsonAsync(
                "/api/route/workflow-results/files?userId=user-bob",
                new WorkspaceFileSaveRequest("shared/curated-source/asset.bin", "not binary", binaryPreview.Version), JsonOptions);
            Assert.Equal(HttpStatusCode.BadRequest, binarySave.StatusCode);
            var renameBinary = await client.PatchAsJsonAsync(
                "/api/route/workflow-results/entries?userId=user-bob",
                new WorkspaceEntryRenameRequest("shared/curated-source/asset.bin", "renamed-asset"), JsonOptions);
            Assert.Equal(HttpStatusCode.OK, renameBinary.StatusCode);
            var moveBinary = await client.PostAsJsonAsync(
                "/api/route/workflow-results/entries/move?userId=user-bob",
                new WorkspaceEntryMoveRequest("shared/curated-source/renamed-asset.bin", "shared/curated-source/curation/child"), JsonOptions);
            Assert.Equal(HttpStatusCode.OK, moveBinary.StatusCode);

            var invalidJson = await client.PostAsJsonAsync(
                "/api/route/workflow-results/files?userId=user-bob",
                new WorkspaceFileCreateRequest("shared/curated-source/curation", "data", "{", "json"), JsonOptions);
            Assert.Equal(HttpStatusCode.BadRequest, invalidJson.StatusCode);
            var invalidCanvas = await client.PostAsJsonAsync(
                "/api/route/workflow-results/files?userId=user-bob",
                new WorkspaceFileCreateRequest("shared/curated-source/curation", "diagram", "{\"elements\":{}}", "canvas"), JsonOptions);
            Assert.Equal(HttpStatusCode.BadRequest, invalidCanvas.StatusCode);
            var createdJsonResponse = await client.PostAsJsonAsync(
                "/api/route/workflow-results/files?userId=user-bob",
                new WorkspaceFileCreateRequest("shared/curated-source/curation", "data", "{\"ok\":true}", "json"), JsonOptions);
            Assert.Equal(HttpStatusCode.OK, createdJsonResponse.StatusCode);
            var createdJson = await createdJsonResponse.Content.ReadFromJsonAsync<WorkspaceFilePreview>(JsonOptions);
            var invalidJsonSave = await client.PutAsJsonAsync(
                "/api/route/workflow-results/files?userId=user-bob",
                new WorkspaceFileSaveRequest("shared/curated-source/curation/data.json", "{", createdJson!.Version), JsonOptions);
            Assert.Equal(HttpStatusCode.BadRequest, invalidJsonSave.StatusCode);
            Assert.Equal("{\"ok\":true}", await File.ReadAllTextAsync(Path.Combine(resultRoot, "curation", "data.json")));

            var renameJson = await client.PatchAsJsonAsync(
                "/api/route/workflow-results/entries?userId=user-bob",
                new WorkspaceEntryRenameRequest("shared/curated-source/curation/data.json", "renamed"), JsonOptions);
            Assert.Equal(HttpStatusCode.OK, renameJson.StatusCode);
            var crossResultMove = await client.PostAsJsonAsync(
                "/api/route/workflow-results/entries/move?userId=user-bob",
                new WorkspaceEntryMoveRequest("shared/curated-source/curation/renamed.json", "shared/other-source"), JsonOptions);
            Assert.Equal(HttpStatusCode.BadRequest, crossResultMove.StatusCode);
            var moveJson = await client.PostAsJsonAsync(
                "/api/route/workflow-results/entries/move?userId=user-bob",
                new WorkspaceEntryMoveRequest("shared/curated-source/curation/renamed.json", "shared/curated-source/curation/child"), JsonOptions);
            Assert.Equal(HttpStatusCode.OK, moveJson.StatusCode);
            var deleteJson = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/route/workflow-results/entries?userId=user-bob")
            {
                Content = JsonContent.Create(new WorkspaceEntryDeleteRequest("shared/curated-source/curation/child/renamed.json"), options: JsonOptions)
            });
            Assert.Equal(HttpStatusCode.NoContent, deleteJson.StatusCode);

            using (var scope = factory.Services.CreateScope())
            {
                var results = scope.ServiceProvider.GetRequiredService<IWorkflowResultStore>();
                var snapshot = await results.StageRunInputAsync("curated-source", "user-bob", "follow-up", CancellationToken.None);
                Assert.Equal("data/route/workflow-runs/follow-up/inputs/workflow-result", snapshot.WorkspacePath);
                Assert.True(Directory.Exists(Path.Combine(workspaceRoot, snapshot.WorkspacePath, "empty-folder")));
                Assert.Equal("curated", await File.ReadAllTextAsync(Path.Combine(workspaceRoot, snapshot.WorkspacePath, "notes.md")));
                Assert.Equal(new byte[] { 0, 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(workspaceRoot, snapshot.WorkspacePath, "curation", "child", "renamed-asset.bin")));

                var artifacts = scope.ServiceProvider.GetRequiredService<IWorkflowArtifactStore>();
                var plan = new DelegationPlanEntity
                {
                    PlanId = "follow-up", OwnerAgentId = "owner", OwnerUserId = "user-bob", Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Pending.ToString(), UserPromptSnapshot = "continue", CreatedAt = DateTimeOffset.UtcNow
                };
                var node = new DelegationNodeEntity
                {
                    PlanId = plan.PlanId, NodeId = "root", TargetAgentId = "worker", Task = "continue", DependsOnJson = "[]",
                    Status = DelegationNodeStatus.Blocked.ToString()
                };
                await artifacts.EnsurePlanInitializedAsync(plan, CancellationToken.None);
                await artifacts.PrepareNodeAsync(plan, node, [], CancellationToken.None);
                var access = artifacts.GetAccessScope(plan.PlanId, node.NodeId);
                Assert.Contains(access.ReadOnlyPaths, path => path.EndsWith(Path.Combine("inputs", "workflow-result"), StringComparison.Ordinal));
                Assert.DoesNotContain(artifacts.GetPlanSnapshot(plan.PlanId).Artifacts,
                    artifact => artifact.WorkspacePath.Contains("/inputs/", StringComparison.Ordinal));
                var snapshotFile = Path.Combine(workspaceRoot, snapshot.WorkspacePath, "notes.md");
                artifacts.EnsureWorkflowReadAllowed(plan.PlanId, node.NodeId, snapshotFile);
                Assert.Throws<ToolUsageException>(() => artifacts.EnsureWorkflowWriteAllowed(plan.PlanId, node.NodeId, snapshotFile));

                var unrelatedPlan = new DelegationPlanEntity
                {
                    PlanId = "unrelated", OwnerAgentId = "owner", OwnerUserId = "user-charlie", Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Pending.ToString(), UserPromptSnapshot = "unrelated", CreatedAt = DateTimeOffset.UtcNow
                };
                await artifacts.EnsurePlanInitializedAsync(unrelatedPlan, CancellationToken.None);
                Assert.Throws<WorkflowArtifactReadDeniedException>(() => artifacts.EnsureWorkflowReadAllowed(unrelatedPlan.PlanId, null, snapshotFile));
            }

            var secondSave = await client.PutAsJsonAsync(
                "/api/route/workflow-results/files?userId=user-bob",
                new WorkspaceFileSaveRequest("shared/curated-source/notes.md", "changed later", saved.Version), JsonOptions);
            Assert.Equal(HttpStatusCode.OK, secondSave.StatusCode);
            Assert.Equal("curated", await File.ReadAllTextAsync(Path.Combine(workspaceRoot, "data", "route", "workflow-runs", "follow-up", "inputs", "workflow-result", "notes.md")));

            using (var scope = factory.Services.CreateScope())
            {
                var results = scope.ServiceProvider.GetRequiredService<IWorkflowResultStore>();
                Assert.True(await results.RevokeAsync("curated-source", "user-alice", "user-bob", CancellationToken.None));
            }
            var revokedSave = await client.PutAsJsonAsync(
                "/api/route/workflow-results/files?userId=user-bob",
                new WorkspaceFileSaveRequest("shared/curated-source/notes.md", "revoked", (await secondSave.Content.ReadFromJsonAsync<WorkspaceFilePreview>(JsonOptions))!.Version), JsonOptions);
            Assert.Equal(HttpStatusCode.NotFound, revokedSave.StatusCode);
        }
        finally
        {
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    private sealed class RouteApiFactory(
        string databaseConnection,
        string? agentsRoot = null,
        string? settingsBaseUrl = null,
        IHttpClientFactory? sessionHttpClientFactory = null,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        bool disableHostedServices = false,
        Action<IServiceCollection>? configureTestServices = null) : WebApplicationFactory<RouteQueue>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<OpenParrot.Shared.Security.IUserLifecycleClient>();
                services.AddSingleton<OpenParrot.Shared.Security.IUserLifecycleClient>(new TestUserLifecycle());
            });
            builder.UseSetting("OpenParrot:RouteConnectionString", databaseConnection);
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:SessionBaseUrl", "http://openparrot-session");
            TestJwtKeys.Configure(builder);
            if (extraSettings is not null)
            {
                foreach (var pair in extraSettings)
                {
                    builder.UseSetting(pair.Key, pair.Value);
                }
            }

            if (!string.IsNullOrWhiteSpace(agentsRoot))
            {
                builder.UseSetting("OpenParrot:Agents:ConfigRoot", agentsRoot);
            }

            if (!string.IsNullOrWhiteSpace(settingsBaseUrl))
            {
                builder.UseSetting("OpenParrot:SettingsBaseUrl", settingsBaseUrl);
            }

            if (sessionHttpClientFactory is not null || disableHostedServices || configureTestServices is not null)
            {
                builder.ConfigureTestServices(services =>
                {
                    if (disableHostedServices)
                    {
                        services.RemoveAll<IHostedService>();
                    }
                    if (sessionHttpClientFactory is not null)
                    {
                        services.RemoveAll<IHttpClientFactory>();
                        services.AddSingleton(sessionHttpClientFactory);
                    }
                    configureTestServices?.Invoke(services);
                });
            }
        }
    }

    private sealed class BlockingArtifactGate : IDisposable
    {
        private readonly ManualResetEventSlim release = new(false);
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Block()
        {
            Entered.TrySetResult(true);
            release.Wait();
        }

        public void Release() => release.Set();
        public void Dispose() => release.Dispose();
    }

    private sealed class BlockingWorkflowArtifactStore(IWorkflowArtifactStore inner, BlockingArtifactGate gate) : IWorkflowArtifactStore
    {
        public WorkflowNodeArtifactPaths GetNodePaths(string planId, string nodeId) => inner.GetNodePaths(planId, nodeId);

        public WorkflowPlanArtifactSnapshot GetPlanSnapshot(string planId)
        {
            gate.Block();
            return inner.GetPlanSnapshot(planId);
        }

        public IReadOnlyList<string> GetPreparedOutputDirectories(string planId) => inner.GetPreparedOutputDirectories(planId);
        public WorkflowArtifactAccessScope GetAccessScope(string planId, string? nodeId) => inner.GetAccessScope(planId, nodeId);
        public Task EnsurePlanInitializedAsync(DelegationPlanEntity plan, CancellationToken cancellationToken) => inner.EnsurePlanInitializedAsync(plan, cancellationToken);
        public Task PrepareNodeAsync(DelegationPlanEntity plan, DelegationNodeEntity node, IReadOnlyList<DelegationNodeEntity> dependencies, CancellationToken cancellationToken) => inner.PrepareNodeAsync(plan, node, dependencies, cancellationToken);
        public Task RecordNodeResultAsync(DelegationPlanEntity plan, DelegationNodeEntity node, DelegationNodeStatus status, string? finalText, string? failureReason, DateTimeOffset completedAt, CancellationToken cancellationToken) => inner.RecordNodeResultAsync(plan, node, status, finalText, failureReason, completedAt, cancellationToken);
        public void EnsureWorkflowReadAllowed(string? artifactPlanId, string? artifactNodeId, string fullPath) => inner.EnsureWorkflowReadAllowed(artifactPlanId, artifactNodeId, fullPath);
        public void EnsureWorkflowWriteAllowed(string? artifactPlanId, string? artifactNodeId, string fullPath, bool allowOutputRoot = false, string argumentPath = "path") => inner.EnsureWorkflowWriteAllowed(artifactPlanId, artifactNodeId, fullPath, allowOutputRoot, argumentPath);
        public Task<int> DeleteExpiredRunDirectoriesAsync(DateTimeOffset cutoff, IReadOnlyCollection<string> activePlanIds, IReadOnlyCollection<string> expiredTerminalPlanIds, CancellationToken cancellationToken) => inner.DeleteExpiredRunDirectoriesAsync(cutoff, activePlanIds, expiredTerminalPlanIds, cancellationToken);
    }

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            return new HttpClient(new StubHttpMessageHandler(responseFactory), disposeHandler: true);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = responseFactory(request);
            if (IsUsageLimitStatusRequest(request)
                && response.StatusCode == HttpStatusCode.Accepted)
            {
                response.Dispose();
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, UnlimitedUsageLimitStatus(request)));
            }

            return Task.FromResult(response);
        }
    }

    private static bool IsUsageLimitStatusRequest(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get
        && request.RequestUri?.AbsolutePath.StartsWith("/api/usage-limits/users/", StringComparison.Ordinal) == true;

    private static UserUsageLimitStatus UnlimitedUsageLimitStatus(HttpRequestMessage request)
    {
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        var userId = Uri.UnescapeDataString(path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "u-1");
        var now = DateTimeOffset.UtcNow;
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        return new UserUsageLimitStatus(
            UserId: userId,
            Kind: UserUsageLimitKind.Unlimited,
            TokenLimit: null,
            MoneyLimit: null,
            PeriodStartUtc: monthStart,
            PeriodEndUtc: monthStart.AddMonths(1),
            NextAutomaticResetUtc: monthStart.AddMonths(1),
            LastManualResetAt: null,
            InputTokens: 0,
            OutputTokens: 0,
            TotalTokens: 0,
            EstimatedCost: 0m,
            RemainingTokens: null,
            RemainingAmount: null,
            UsageRatio: null,
            State: UserUsageLimitState.Unlimited,
            HasPartialCost: false);
    }

    private static HttpResponseMessage JsonResponse<T>(HttpStatusCode statusCode, T payload)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
    }
}
