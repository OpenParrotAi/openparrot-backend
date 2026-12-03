using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class ChatUsageTests(PostgresFixture postgres)
{
    private async Task<SessionDbContext> DatabaseAsync(bool migrate = true)
    {
        var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("chat_usage")).Options);
        if (migrate) await db.Database.MigrateAsync();
        return db;
    }

    private static UsageRecordEntity Usage(string id, string? chat, string agent = "owner", string user = "user", ChannelKind channel = ChannelKind.App) => new()
    {
        UsageId = id, RunId = id, AgentId = agent, UserId = user, Channel = (int)channel,
        ChatSessionId = chat, Provider = "provider", Model = "model", InputTokens = 100,
        OutputTokens = 20, EstimatedCost = 0.000123m, OccurredAt = DateTimeOffset.UtcNow
    };

    [Fact]
    public async Task TotalsIncludeOriginAndChildCallsButExcludeOtherChatsUsersAndChannels()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var chat = await store.CreateChatAsync("owner", "user", default);
        var other = await store.CreateChatAsync("owner", "user", default);
        var stats = new StatisticsService(db, P2PolicyTestValues.SessionPolicy(), TimeProvider.System);
        var empty = (await stats.GetChatUsageAsync("owner", "user", chat.ChatSessionId, default))!;
        Assert.Equal(0, empty.UsageRecordCount);
        Assert.Equal(0m, empty.EstimatedCost);
        Assert.Null(empty.FirstActivityAt);
        Assert.Null(empty.LastActivityAt);

        var missing = Usage("missing", chat.ChatSessionId);
        missing.InputTokens = null;
        missing.OutputTokens = null;
        missing.EstimatedCost = null;
        db.UsageRecords.AddRange(Usage("origin", chat.ChatSessionId), Usage("delegation", chat.ChatSessionId, "child"),
            Usage("workflow", chat.ChatSessionId, "workflow-agent"), Usage("compression", chat.ChatSessionId), missing,
            Usage("other", other.ChatSessionId), Usage("foreign", chat.ChatSessionId, user: "foreign"),
            Usage("channel", chat.ChatSessionId, channel: ChannelKind.Telegram), Usage("unassigned", null));
        await db.SaveChangesAsync();

        var result = (await stats.GetChatUsageAsync("owner", "user", chat.ChatSessionId, default))!;
        Assert.Equal(400, result.InputTokens);
        Assert.Equal(80, result.OutputTokens);
        Assert.Equal(0.000492m, result.EstimatedCost);
        Assert.Equal(5, result.UsageRecordCount);
        Assert.Equal(4, result.KnownCostRecordCount);
        Assert.Equal(1, result.UnavailableCostRecordCount);
        Assert.Equal(1, result.MissingInputTokenRecordCount);
        Assert.Equal(1, result.MissingOutputTokenRecordCount);
        Assert.Equal(730, result.UsageRetentionDays);
        Assert.NotNull(result.FirstActivityAt);
        Assert.True(result.LastActivityAt >= result.FirstActivityAt);
        Assert.Null(await stats.GetChatUsageAsync("owner", "foreign", chat.ChatSessionId, default));
        Assert.Null(await stats.GetChatUsageAsync("child", "user", chat.ChatSessionId, default));
        Assert.Null(await stats.GetChatUsageAsync("owner", "user", "missing", default));
    }

    [Fact]
    public async Task ValidatedRunAttributionSurvivesTranscriptAndRunDeletionAndUsageRemainsIdempotent()
    {
        await using var db = await DatabaseAsync();
        var now = DateTimeOffset.UtcNow;
        var store = new SessionStore(db);
        var chat = await store.CreateChatAsync("owner", "user", default);
        await store.AddRunAsync(new("run", "child", "user", ChannelKind.App, RunStatus.Completed,
            now.AddDays(-8), CompletedAt: now.AddDays(-8), ChatSessionId: chat.ChatSessionId), default);
        db.RunSteps.Add(new RunStepEntity { StepId = "step", RunId = "run", StepOrder = 1,
            StepType = (int)RunStepType.ModelResponse, Status = "completed", StartedAt = now,
            Provider = "provider", Model = "model" });
        await db.SaveChangesAsync();
        var stats = new StatisticsService(db, P2PolicyTestValues.SessionPolicy(), P2PolicyTestValues.TimeProviderAt(now));
        var submission = new UsageRecordSubmission("run", "child", "user", ChannelKind.App, "provider", "model",
            100, 20, 0m, now, StepId: "step", UsageId: "usage");
        var record = await stats.AddUsageRecordAsync(submission, default);
        Assert.Equal(chat.ChatSessionId, record.ChatSessionId);
        await stats.AddUsageRecordAsync(submission, default);
        await store.AddMessageAsync("owner", new("question", "user", "Question", ChannelKind.App, now,
            Role: SessionMessageRole.User, Kind: SessionMessageKind.User, ChatSessionId: chat.ChatSessionId), default);
        await store.ClearMessagesAsync("owner", "user", ChannelKind.App, default, chat.ChatSessionId);
        var unchanged = (await stats.GetChatUsageAsync("owner", "user", chat.ChatSessionId, default))!;
        Assert.Equal(1, unchanged.UsageRecordCount);
        Assert.Equal(1, unchanged.KnownCostRecordCount);
        Assert.Equal(0m, unchanged.EstimatedCost);

        await store.CleanupExpiredHistoryAsync(new SessionRetentionCutoffs(now.AddDays(-7), now.AddDays(-30), now.AddDays(-90), now.AddDays(-90), 100), default);
        Assert.Empty(await db.Runs.AsNoTracking().ToListAsync());
        Assert.Equal(100, (await stats.GetChatUsageAsync("owner", "user", chat.ChatSessionId, default))!.InputTokens);
        await store.CleanupExpiredHistoryAsync(now.AddDays(1), default);
        Assert.Equal(0, (await stats.GetChatUsageAsync("owner", "user", chat.ChatSessionId, default))!.UsageRecordCount);
    }

    [Fact]
    public async Task MigrationBackfillsOnlyMatchingExistingRuns()
    {
        await using var db = await DatabaseAsync(migrate: false);
        await db.GetService<IMigrator>().MigrateAsync("20260925164105_ChatSessions");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "Runs" ("RunId", "AgentId", "UserId", "Channel", "Status", "CreatedAt", "ChatSessionId")
            VALUES ('run', 'child', 'user', 1, 0, CURRENT_TIMESTAMP, 'origin-chat');
            INSERT INTO "UsageRecords" ("UsageId", "RunId", "AgentId", "UserId", "Channel", "Provider", "Model", "OccurredAt")
            VALUES ('matching', 'run', 'child', 'user', 1, 'provider', 'model', CURRENT_TIMESTAMP),
                   ('foreign-user', 'run', 'child', 'other', 1, 'provider', 'model', CURRENT_TIMESTAMP),
                   ('foreign-agent', 'run', 'other', 'user', 1, 'provider', 'model', CURRENT_TIMESTAMP),
                   ('foreign-channel', 'run', 'child', 'user', 2, 'provider', 'model', CURRENT_TIMESTAMP),
                   ('expired-run', 'missing-run', 'child', 'user', 1, 'provider', 'model', CURRENT_TIMESTAMP);
            """);
        await db.Database.MigrateAsync();
        var records = await db.UsageRecords.AsNoTracking().ToListAsync();
        Assert.Equal("origin-chat", records.Single(x => x.UsageId == "matching").ChatSessionId);
        Assert.All(records.Where(x => x.UsageId != "matching"), x => Assert.Null(x.ChatSessionId));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task SessionEndpointRequiresReadAuthorityAndReturns404ForForeignChats()
    {
        await using var db = await DatabaseAsync();
        var chat = await new SessionStore(db).CreateChatAsync("owner", "user", default);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["OpenParrot:Security:AllowLegacyInternalApiKey"] = "true";
        builder.Configuration["OpenParrot:Security:InternalApiKey"] = "unit-test-internal-api-key-6c8a1e4f9b2d7530";
        builder.Configuration["OpenParrot:Security:InternalScopes"] = OpenParrotSecurity.ScopeSessionsRead;
        builder.Services.AddSingleton(new SessionStore(db));
        builder.Services.AddSingleton(new StatisticsService(db, P2PolicyTestValues.SessionPolicy(), TimeProvider.System));
        await using var app = builder.Build();
        var moduleType = typeof(SessionStore).Assembly.GetType("OpenParrot.Session.Services.Endpoints.ChatSessionEndpointModule", true)!;
        ((IEndpointModule)Activator.CreateInstance(moduleType, nonPublic: true)!).MapEndpoints(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        var path = $"/api/agents/owner/chat-sessions/{chat.ChatSessionId}/usage";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path + "?userId=user")).StatusCode);
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, builder.Configuration["OpenParrot:Security:InternalApiKey"]);
        var response = await client.GetAsync(path + "?userId=user");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(0, (await response.Content.ReadFromJsonAsync<ChatSessionUsage>())!.UsageRecordCount);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path + "?userId=other")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/agents/other/chat-sessions/" + chat.ChatSessionId + "/usage?userId=user")).StatusCode);
        builder.Configuration["OpenParrot:Security:InternalScopes"] = OpenParrotSecurity.ScopeSessionsWrite;
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path + "?userId=user")).StatusCode);
    }
}
