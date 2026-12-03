using Microsoft.EntityFrameworkCore;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class SessionStoreTests(PostgresFixture postgres)
{
    [Fact]
    public async Task ChatActivity_TracksModelAndToolSteps_AndRejectsForeignChats()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("session");
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options;
        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();
        var store = new SessionStore(dbContext);
        var chat = await store.CreateChatAsync("jarvis", "alice", CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        Assert.Null(await store.GetChatActivityAsync("jarvis", "bob", chat.ChatSessionId, CancellationToken.None));
        Assert.Null(await store.GetChatActivityAsync("other-agent", "alice", chat.ChatSessionId, CancellationToken.None));
        Assert.Equal("idle", (await store.GetChatActivityAsync("jarvis", "alice", chat.ChatSessionId, CancellationToken.None))!.State);

        await store.AddRunAsync(new Run("run-activity", "jarvis", "alice", ChannelKind.App,
            RunStatus.Running, now, ChatSessionId: chat.ChatSessionId), CancellationToken.None);
        Assert.Equal("thinking", (await store.GetChatActivityAsync("jarvis", "alice", chat.ChatSessionId, CancellationToken.None))!.State);
        await store.AddRunStepAsync(new RunStep("tool-start", "run-activity", 1, RunStepType.ToolCallRequested,
            "requested", "web_search", "private input", null, now), CancellationToken.None);
        var tool = await store.GetChatActivityAsync("jarvis", "alice", chat.ChatSessionId, CancellationToken.None);
        Assert.Equal("tool", tool!.State);
        Assert.Equal("web_search", tool.ToolName);
        await store.AddRunStepAsync(new RunStep("tool-end", "run-activity", 2, RunStepType.ToolCallCompleted,
            "completed", "web_search", null, "private output", now), CancellationToken.None);
        Assert.Equal("thinking", (await store.GetChatActivityAsync("jarvis", "alice", chat.ChatSessionId, CancellationToken.None))!.State);
        await store.UpdateRunAsync("run-activity", new RunUpdate(RunStatus.WaitingForInput), CancellationToken.None);
        Assert.Equal("waiting", (await store.GetChatActivityAsync("jarvis", "alice", chat.ChatSessionId, CancellationToken.None))!.State);
        await store.UpdateRunAsync("run-activity", new RunUpdate(RunStatus.Failed), CancellationToken.None);
        Assert.Equal("idle", (await store.GetChatActivityAsync("jarvis", "alice", chat.ChatSessionId, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task HistoryCompression_PreservesTranscript_AndKeepsNewestFourUserTurnsRaw()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(databaseConnection).Options;
        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();
        var store = new SessionStore(dbContext);
        await store.UpsertHistoryMetricsAsync("jarvis", new SessionHistoryMetricsUpdate(
            "u-1", ChannelKind.App, 1000, 80000, false, DateTimeOffset.UtcNow, "run-observed"), CancellationToken.None);

        for (var turn = 1; turn <= 6; turn++)
        {
            await store.AddMessageAsync("jarvis", new SessionMessage(
                string.Empty, "u-1", $"user-{turn}", ChannelKind.App, DateTimeOffset.UtcNow,
                $"run-{turn}", SessionMessageRole.User, SessionMessageKind.User), CancellationToken.None);
            await store.AddMessageAsync("jarvis", new SessionMessage(
                string.Empty, "u-1", $"assistant-{turn}", ChannelKind.App, DateTimeOffset.UtcNow,
                $"run-{turn}", SessionMessageRole.Assistant, SessionMessageKind.Assistant), CancellationToken.None);
        }

        var operation = await store.BeginHistoryCompressionAsync("jarvis", new HistoryCompressionStartRequest(
            "u-1", ChannelKind.App, "compression-1", DateTimeOffset.UtcNow), CancellationToken.None);
        var source = await store.GetHistoryCompressionSourceAsync(operation.OperationId, CancellationToken.None);

        Assert.NotNull(source);
        Assert.Equal(4, source!.Messages.Count);
        Assert.Equal("user-1", source.Messages[0].Content);
        Assert.Equal("assistant-2", source.Messages[^1].Content);
        Assert.Equal(8, source.RetainedMessages.Count);
        Assert.Equal("user-3", source.RetainedMessages[0].Content);

        var completed = await store.CompleteHistoryCompressionAsync(operation.OperationId,
            new HistoryCompressionCompleteRequest("User discussed turns one and two.", "OpenAI", "test-model", 50, 10, 40, 4, DateTimeOffset.UtcNow),
            CancellationToken.None);
        var context = await store.GetModelContextAsync("jarvis", "u-1", ChannelKind.App, 20, CancellationToken.None);
        var transcript = await store.GetMessagesAsync("jarvis", "u-1", ChannelKind.App, 50, null, CancellationToken.None);

        Assert.Equal(HistoryCompressionStatus.Succeeded, completed!.Status);
        Assert.Equal("User discussed turns one and two.", context.Summary);
        Assert.Equal(8, context.Messages.Count);
        Assert.Equal("user-3", context.Messages[0].Content);
        Assert.DoesNotContain(context.Messages, message => message.Content is "user-1" or "assistant-1" or "user-2" or "assistant-2");
        Assert.Equal(12, transcript.Count);
        Assert.All(transcript, message => Assert.Equal(HistoryMetricProvenance.EstimatedAfterCompression, message.ChatHistoryInputTokensProvenance));
    }

    [Fact]
    public async Task HistoryCompression_RequiresMoreThanFourCompletedUserTurns()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(databaseConnection).Options;
        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();
        var store = new SessionStore(dbContext);
        for (var turn = 1; turn <= 4; turn++)
        {
            await store.AddMessageAsync("jarvis", new SessionMessage(string.Empty, "u-1", $"u{turn}", ChannelKind.App, DateTimeOffset.UtcNow, $"r{turn}", SessionMessageRole.User, SessionMessageKind.User), CancellationToken.None);
            await store.AddMessageAsync("jarvis", new SessionMessage(string.Empty, "u-1", $"a{turn}", ChannelKind.App, DateTimeOffset.UtcNow, $"r{turn}", SessionMessageRole.Assistant, SessionMessageKind.Assistant), CancellationToken.None);
        }

        var error = await Assert.ThrowsAsync<HistoryCompressionConflictException>(() =>
            store.BeginHistoryCompressionAsync("jarvis", new HistoryCompressionStartRequest(
                "u-1", ChannelKind.App, "compression-short", DateTimeOffset.UtcNow), CancellationToken.None));

        Assert.Equal("nothing_to_compress", error.Code);
    }

    [Fact]
    public async Task HistoryCompression_AllowsAnIdleChatDespiteAStaleRunningRun()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(databaseConnection).Options;
        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();
        var store = new SessionStore(dbContext);

        for (var turn = 1; turn <= 6; turn++)
        {
            await store.AddMessageAsync("jarvis", new SessionMessage(
                string.Empty, "u-1", $"user-{turn}", ChannelKind.App, DateTimeOffset.UtcNow,
                $"run-{turn}", SessionMessageRole.User, SessionMessageKind.User), CancellationToken.None);
            await store.AddMessageAsync("jarvis", new SessionMessage(
                string.Empty, "u-1", $"assistant-{turn}", ChannelKind.App, DateTimeOffset.UtcNow,
                $"run-{turn}", SessionMessageRole.Assistant, SessionMessageKind.Assistant), CancellationToken.None);
        }

        await store.AddRunAsync(new Run(
            "stale-running-run", "jarvis", "u-1", ChannelKind.App, RunStatus.Running,
            DateTimeOffset.UtcNow, StartedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        var operation = await store.BeginHistoryCompressionAsync("jarvis", new HistoryCompressionStartRequest(
            "u-1", ChannelKind.App, "compression-stale-running-run", DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal(HistoryCompressionStatus.Queued, operation.Status);
    }

    [Fact]
    public async Task HistoryCompression_BlocksAnUnresolvedWaitingForInputRun()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(databaseConnection).Options;
        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();
        var store = new SessionStore(dbContext);

        for (var turn = 1; turn <= 6; turn++)
        {
            await store.AddMessageAsync("jarvis", new SessionMessage(
                string.Empty, "u-1", $"user-{turn}", ChannelKind.App, DateTimeOffset.UtcNow,
                $"run-{turn}", SessionMessageRole.User, SessionMessageKind.User), CancellationToken.None);
            await store.AddMessageAsync("jarvis", new SessionMessage(
                string.Empty, "u-1", $"assistant-{turn}", ChannelKind.App, DateTimeOffset.UtcNow,
                $"run-{turn}", SessionMessageRole.Assistant, SessionMessageKind.Assistant), CancellationToken.None);
        }

        await store.AddRunAsync(new Run(
            "waiting-run", "jarvis", "u-1", ChannelKind.App, RunStatus.WaitingForInput,
            DateTimeOffset.UtcNow, StartedAt: DateTimeOffset.UtcNow), CancellationToken.None);
        await store.CreatePendingQuestionAsync(new PendingQuestionCreate(
            "pending-question", "waiting-run", "tool-call", "jarvis", "u-1", ChannelKind.App, []), CancellationToken.None);

        var error = await Assert.ThrowsAsync<HistoryCompressionConflictException>(() =>
            store.BeginHistoryCompressionAsync("jarvis", new HistoryCompressionStartRequest(
                "u-1", ChannelKind.App, "compression-waiting-run", DateTimeOffset.UtcNow), CancellationToken.None));

        Assert.Equal("chat_not_idle", error.Code);
    }

    [Fact]
    public async Task AddRunAndSteps_PersistsAndReturnsOrderedRows()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);

        var run = await store.AddRunAsync(new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Status: RunStatus.Queued,
            CreatedAt: default,
            CorrelationId: "corr-1"), CancellationToken.None);

        await store.UpdateRunAsync(run.RunId, new RunUpdate(
            Status: RunStatus.Running,
            StartedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        await store.AddRunStepAsync(new RunStep(
            StepId: string.Empty,
            RunId: run.RunId,
            StepOrder: 2,
            StepType: RunStepType.ModelResponse,
            Status: "completed",
            Name: "response",
            Input: "{}",
            Output: "done",
            StartedAt: default,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        await store.AddRunStepAsync(new RunStep(
            StepId: string.Empty,
            RunId: run.RunId,
            StepOrder: 1,
            StepType: RunStepType.ModelRequest,
            Status: "completed",
            Name: "request",
            Input: "hello",
            Output: null,
            StartedAt: default,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        var storedRun = await store.GetRunAsync(run.RunId, CancellationToken.None);
        var steps = await store.GetRunStepsAsync(run.RunId, CancellationToken.None);

        Assert.NotNull(storedRun);
        Assert.Equal(RunStatus.Running, storedRun!.Status);
        Assert.Equal("corr-1", storedRun.CorrelationId);
        Assert.Equal(2, steps.Count);
        Assert.Equal(1, steps[0].StepOrder);
        Assert.Equal(2, steps[1].StepOrder);
        Assert.Equal(RunStepType.ModelRequest, steps[0].StepType);    }

    [Fact]
    public async Task GetRunAndRecentRuns_IncludeAggregatedUsage_AndHidePartialCost()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);

        var completeRun = await store.AddRunAsync(new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Status: RunStatus.Completed,
            CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-2)), CancellationToken.None);
        var partialRun = await store.AddRunAsync(new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-2",
            Channel: ChannelKind.App,
            Status: RunStatus.Completed,
            CreatedAt: DateTimeOffset.UtcNow.AddMinutes(-1)), CancellationToken.None);

        dbContext.UsageRecords.AddRange(
            new UsageRecordEntity
            {
                UsageId = Guid.NewGuid().ToString("N"),
                RunId = completeRun.RunId,
                AgentId = completeRun.AgentId,
                UserId = completeRun.UserId,
                Channel = (int)completeRun.Channel,
                Provider = "OpenAI",
                Model = "gpt-5.4-mini",
                InputTokens = 100,
                OutputTokens = 40,
                EstimatedCost = 0.0123m,
                OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-2)
            },
            new UsageRecordEntity
            {
                UsageId = Guid.NewGuid().ToString("N"),
                RunId = completeRun.RunId,
                AgentId = completeRun.AgentId,
                UserId = completeRun.UserId,
                Channel = (int)completeRun.Channel,
                Provider = "OpenAI",
                Model = "gpt-5.4-mini",
                InputTokens = 20,
                OutputTokens = 10,
                EstimatedCost = 0.0017m,
                OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-2)
            },
            new UsageRecordEntity
            {
                UsageId = Guid.NewGuid().ToString("N"),
                RunId = partialRun.RunId,
                AgentId = partialRun.AgentId,
                UserId = partialRun.UserId,
                Channel = (int)partialRun.Channel,
                Provider = "OpenAI",
                Model = "gpt-5.4-mini",
                InputTokens = 30,
                OutputTokens = 15,
                EstimatedCost = null,
                OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
        await dbContext.SaveChangesAsync();

        var storedRun = await store.GetRunAsync(completeRun.RunId, CancellationToken.None);
        var recentRuns = await store.GetRecentRunsByAgentAsync("jarvis", 10, CancellationToken.None);

        Assert.NotNull(storedRun);
        Assert.Equal(120, storedRun!.InputTokens);
        Assert.Equal(50, storedRun.OutputTokens);
        Assert.Equal(0.014m, storedRun.EstimatedCost);

        var storedPartialRun = Assert.Single(recentRuns, run => run.RunId == partialRun.RunId);
        Assert.Equal(30, storedPartialRun.InputTokens);
        Assert.Equal(15, storedPartialRun.OutputTokens);
        Assert.Null(storedPartialRun.EstimatedCost);    }

    [Fact]
    public async Task AddAndQueryMessages_PreservesRoleMetadata_AndFiltersByUserChannel()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);

        await store.AddMessageAsync("jarvis", new SessionMessage(
            MessageId: string.Empty,
            UserId: "u-1",
            Content: "hello",
            Channel: ChannelKind.App,
            Timestamp: DateTimeOffset.UtcNow.AddMinutes(-2),
            RunId: "run-1",
            Role: SessionMessageRole.User,
            Kind: SessionMessageKind.User), CancellationToken.None);

        await store.AddMessageAsync("jarvis", new SessionMessage(
            MessageId: string.Empty,
            UserId: "u-1",
            Content: "hi there",
            Channel: ChannelKind.App,
            Timestamp: DateTimeOffset.UtcNow.AddMinutes(-1),
            RunId: "run-1",
            Role: SessionMessageRole.Assistant,
            Kind: SessionMessageKind.Assistant), CancellationToken.None);

        await store.AddMessageAsync("jarvis", new SessionMessage(
            MessageId: string.Empty,
            UserId: "u-2",
            Content: "other",
            Channel: ChannelKind.Telegram,
            Timestamp: DateTimeOffset.UtcNow,
            RunId: "run-2",
            Role: SessionMessageRole.User,
            Kind: SessionMessageKind.User), CancellationToken.None);

        var messages = await store.GetMessagesAsync("jarvis", "u-1", ChannelKind.App, 10, null, CancellationToken.None);

        Assert.Equal(2, messages.Count);
        Assert.Equal(SessionMessageRole.User, messages[0].Role);
        Assert.Equal(SessionMessageKind.User, messages[0].Kind);
        Assert.Equal("run-1", messages[0].RunId);
        Assert.Equal(SessionMessageRole.Assistant, messages[1].Role);
        Assert.All(messages, message => Assert.True(message.SequenceId > 0));    }

    [Fact]
    public async Task ListNotificationsAsync_OrdersNewestFirst_AndFiltersUnread()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);
        var oldestTimestamp = DateTimeOffset.UtcNow.AddMinutes(-3);
        var middleTimestamp = DateTimeOffset.UtcNow.AddMinutes(-2);
        var newestTimestamp = DateTimeOffset.UtcNow.AddMinutes(-1);

        var oldest = await store.AddNotificationAsync(new UserNotificationCreate(
            UserId: "u-1",
            Source: "session",
            Severity: "info",
            Title: "oldest",
            Message: "first",
            CreatedAt: oldestTimestamp), CancellationToken.None);

        await store.AddNotificationAsync(new UserNotificationCreate(
            UserId: "u-1",
            Source: "session",
            Severity: "warning",
            Title: "middle",
            Message: "second",
            CreatedAt: middleTimestamp), CancellationToken.None);

        var newest = await store.AddNotificationAsync(new UserNotificationCreate(
            UserId: "u-1",
            Source: "session",
            Severity: "error",
            Title: "newest",
            Message: "third",
            CreatedAt: newestTimestamp), CancellationToken.None);

        await store.MarkAllNotificationsReadAsync(oldest.UserId, CancellationToken.None);

        var unread = await store.AddNotificationAsync(new UserNotificationCreate(
            UserId: "u-1",
            Source: "session",
            Severity: "info",
            Title: "after-read",
            Message: "fourth",
            CreatedAt: newestTimestamp.AddMinutes(1)), CancellationToken.None);

        var allNotifications = await store.ListNotificationsAsync("u-1", 3, false, CancellationToken.None);
        var unreadNotifications = await store.ListNotificationsAsync("u-1", 10, true, CancellationToken.None);

        Assert.Equal(1, allNotifications.UnreadCount);
        Assert.Equal(3, allNotifications.Notifications.Count);
        Assert.Equal(unread.NotificationId, allNotifications.Notifications[0].NotificationId);
        Assert.Equal(newest.NotificationId, allNotifications.Notifications[1].NotificationId);
        Assert.Equal("middle", allNotifications.Notifications[2].Title);

        var unreadOnlyNotification = Assert.Single(unreadNotifications.Notifications);
        Assert.Equal(unread.NotificationId, unreadOnlyNotification.NotificationId);
        Assert.Equal(1, unreadNotifications.UnreadCount);    }

    [Fact]
    public async Task ClearMessagesAsync_DeletesOnlyScopedMessages()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);

        await store.AddMessageAsync("jarvis", new SessionMessage(string.Empty, "u-1", "one", ChannelKind.App, DateTimeOffset.UtcNow, "run-1", SessionMessageRole.User, SessionMessageKind.User), CancellationToken.None);
        await store.AddMessageAsync("jarvis", new SessionMessage(string.Empty, "u-1", "two", ChannelKind.App, DateTimeOffset.UtcNow, "run-2", SessionMessageRole.Assistant, SessionMessageKind.Assistant), CancellationToken.None);
        await store.AddMessageAsync("jarvis", new SessionMessage(string.Empty, "u-1", "telegram", ChannelKind.Telegram, DateTimeOffset.UtcNow, "run-3", SessionMessageRole.User, SessionMessageKind.User), CancellationToken.None);
        await store.AddMessageAsync("jarvis", new SessionMessage(string.Empty, "u-2", "other user", ChannelKind.App, DateTimeOffset.UtcNow, "run-4", SessionMessageRole.User, SessionMessageKind.User), CancellationToken.None);

        var cleared = await store.ClearMessagesAsync("jarvis", "u-1", ChannelKind.App, CancellationToken.None);

        Assert.Equal(2, cleared.DeletedMessageCount);
        Assert.Empty(await store.GetMessagesAsync("jarvis", "u-1", ChannelKind.App, 10, null, CancellationToken.None));
        Assert.Single(await store.GetMessagesAsync("jarvis", "u-1", ChannelKind.Telegram, 10, null, CancellationToken.None));
        Assert.Single(await store.GetMessagesAsync("jarvis", "u-2", ChannelKind.App, 10, null, CancellationToken.None));    }

    [Fact]
    public async Task HistoryMetrics_DecorateMessages_CreateNotification_AndResetOnClear()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);
        await store.AddMessageAsync("jarvis", new SessionMessage(string.Empty, "u-1", "hello", ChannelKind.App, DateTimeOffset.UtcNow, "run-1", SessionMessageRole.User, SessionMessageKind.User), CancellationToken.None);

        await store.UpsertHistoryMetricsAsync("jarvis", new SessionHistoryMetricsUpdate(
            UserId: "u-1",
            Channel: ChannelKind.App,
            InputTokens: 81000,
            WarningThreshold: 80000,
            WarnForChatHistorySize: true,
            ObservedAt: DateTimeOffset.UtcNow,
            RunId: "run-1",
            AgentDisplayName: "Jarvis"), CancellationToken.None);
        await store.UpsertHistoryMetricsAsync("jarvis", new SessionHistoryMetricsUpdate(
            UserId: "u-1",
            Channel: ChannelKind.App,
            InputTokens: 82000,
            WarningThreshold: 80000,
            WarnForChatHistorySize: true,
            ObservedAt: DateTimeOffset.UtcNow,
            RunId: "run-2",
            AgentDisplayName: "Jarvis"), CancellationToken.None);

        var messages = await store.GetMessagesAsync("jarvis", "u-1", ChannelKind.App, 10, null, CancellationToken.None);
        var message = Assert.Single(messages);
        Assert.Equal(82000, message.ChatHistoryInputTokens);
        Assert.Equal(80000, message.ChatHistoryInputTokenWarningThreshold);
        Assert.True(message.WarnForChatHistorySize);
        Assert.NotNull(message.ChatHistoryInputTokensObservedAt);

        var notifications = await store.ListNotificationsAsync("u-1", 10, false, CancellationToken.None);
        var notification = Assert.Single(notifications.Notifications);
        Assert.Equal("warning", notification.Severity);
        Assert.Equal("jarvis", notification.AgentId);

        await store.ClearMessagesAsync("jarvis", "u-1", ChannelKind.App, CancellationToken.None);

        Assert.Empty(await store.GetMessagesAsync("jarvis", "u-1", ChannelKind.App, 10, null, CancellationToken.None));
        var afterClearNotifications = await store.ListNotificationsAsync("u-1", 10, false, CancellationToken.None);
        Assert.Empty(afterClearNotifications.Notifications);    }

    [Fact]
    public async Task GetMessagesAsync_AfterSequence_ReturnsOnlyNewerMessagesInOrder()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);

        await store.AddMessageAsync("jarvis", new SessionMessage(string.Empty, "u-1", "one", ChannelKind.App, DateTimeOffset.UtcNow.AddMinutes(-3), "run-1", SessionMessageRole.User, SessionMessageKind.User), CancellationToken.None);
        await store.AddMessageAsync("jarvis", new SessionMessage(string.Empty, "u-1", "two", ChannelKind.App, DateTimeOffset.UtcNow.AddMinutes(-2), "run-1", SessionMessageRole.Assistant, SessionMessageKind.Assistant), CancellationToken.None);
        await store.AddMessageAsync("jarvis", new SessionMessage(string.Empty, "u-1", "three", ChannelKind.App, DateTimeOffset.UtcNow.AddMinutes(-1), "run-2", SessionMessageRole.User, SessionMessageKind.User), CancellationToken.None);

        var initial = await store.GetMessagesAsync("jarvis", "u-1", ChannelKind.App, null, null, CancellationToken.None);
        var afterSequence = Assert.IsType<long>(initial[1].SequenceId);

        var newer = await store.GetMessagesAsync("jarvis", "u-1", ChannelKind.App, 10, afterSequence, CancellationToken.None);

        var message = Assert.Single(newer);
        Assert.Equal("three", message.Content);
        Assert.True(message.SequenceId > afterSequence);    }

    [Fact]
    public async Task GetLatestRuntimeInfoAsync_ReturnsLatestObservedModelUsage_ForCurrentConversation()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);
        var run = await store.AddRunAsync(new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Status: RunStatus.Completed,
            CreatedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        await store.AddRunStepAsync(new RunStep(
            StepId: string.Empty,
            RunId: run.RunId,
            StepOrder: 1,
            StepType: RunStepType.ModelResponse,
            Status: "completed",
            Name: "OpenAI",
            Input: null,
            Output: """{"provider":"OpenAI","model":"gpt-5.4-mini","inputTokens":120,"outputTokens":30,"totalTokens":150,"items":[]}""",
            StartedAt: DateTimeOffset.UtcNow.AddSeconds(-1),
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        await store.AddMessageAsync("jarvis", new SessionMessage(
            MessageId: string.Empty,
            UserId: "u-1",
            Content: "final",
            Channel: ChannelKind.App,
            Timestamp: DateTimeOffset.UtcNow,
            RunId: run.RunId,
            Role: SessionMessageRole.Assistant,
            Kind: SessionMessageKind.Assistant), CancellationToken.None);

        var info = await store.GetLatestRuntimeInfoAsync("jarvis", "u-1", ChannelKind.App, CancellationToken.None);

        Assert.NotNull(info);
        Assert.Equal(run.RunId, info!.RunId);
        Assert.Equal("OpenAI", info.Provider);
        Assert.Equal("gpt-5.4-mini", info.Model);
        Assert.Equal(120, info.InputTokens);
        Assert.Equal(30, info.OutputTokens);
        Assert.Equal(150, info.TotalTokens);    }

    [Fact]
    public async Task AddAndQueryMessages_RoundTripsAttachments()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);

        await store.AddMessageAsync("jarvis", new SessionMessage(
            MessageId: string.Empty,
            UserId: "u-1",
            Content: string.Empty,
            Channel: ChannelKind.App,
            Timestamp: DateTimeOffset.UtcNow,
            RunId: "run-attachment",
            Role: SessionMessageRole.User,
            Kind: SessionMessageKind.User,
            Attachments:
            [
                new MessageAttachment("att-1", AttachmentKind.Image, "image/png", null, "diagram.png", 5, "/tmp/diagram.png")
            ]), CancellationToken.None);

        var messages = await store.GetMessagesAsync("jarvis", "u-1", ChannelKind.App, 10, null, CancellationToken.None);

        var message = Assert.Single(messages);
        var attachment = Assert.Single(message.Attachments!);
        Assert.Equal("att-1", attachment.AttachmentId);
        Assert.Equal(AttachmentKind.Image, attachment.Kind);
        Assert.Equal("image/png", attachment.MediaType);
        Assert.Equal("/tmp/diagram.png", attachment.StoragePath);    }

    [Fact]
    public async Task TaskLifecycle_SyncsWithCorrelatedRunTransitions()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);

        var created = await store.AddTaskAsync(new AgentTaskCreate(
            UserId: "u-1",
            AgentId: "jarvis",
            Title: "Draft task",
            Description: "Inspect the workflow"), CancellationToken.None);

        var updated = await store.UpdateBacklogTaskAsync(created.TaskId, new AgentTaskBacklogUpdate(
            UserId: "u-1",
            AgentId: "scribe",
            Title: "Polished task",
            Description: "Inspect the workflow carefully"), CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal("scribe", updated!.AgentId);
        Assert.Equal("Polished task", updated.Title);

        var dispatched = await store.MarkTaskDispatchedAsync(created.TaskId, "u-1", CancellationToken.None);

        Assert.NotNull(dispatched);
        Assert.Equal(AgentTaskStatus.Todos, dispatched!.Status);

        var run = await store.AddRunAsync(new Run(
            RunId: string.Empty,
            AgentId: "scribe",
            UserId: "u-1",
            Channel: ChannelKind.Web,
            Status: RunStatus.Running,
            CreatedAt: DateTimeOffset.UtcNow,
            StartedAt: DateTimeOffset.UtcNow,
            CorrelationId: AgentTaskCorrelation.Build(created.TaskId)), CancellationToken.None);

        var inProgress = await store.GetTaskAsync(created.TaskId, "u-1", CancellationToken.None);

        Assert.NotNull(inProgress);
        Assert.Equal(AgentTaskStatus.InProgress, inProgress!.Status);
        Assert.Equal(run.RunId, inProgress.RunId);
        Assert.NotNull(inProgress.StartedAt);

        await store.AddRunStepAsync(new RunStep(
            StepId: string.Empty,
            RunId: run.RunId,
            StepOrder: 1,
            StepType: RunStepType.FinalResponseStored,
            Status: "completed",
            Name: "final-response",
            Input: null,
            Output: "Created the requested automation.",
            StartedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        await store.UpdateRunAsync(run.RunId, new RunUpdate(
            Status: RunStatus.Completed,
            StartedAt: run.StartedAt,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        var done = await store.GetTaskAsync(created.TaskId, "u-1", CancellationToken.None);

        Assert.NotNull(done);
        Assert.Equal(AgentTaskStatus.Done, done!.Status);
        Assert.NotNull(done.FinishedAt);
        Assert.Equal("Created the requested automation.", done.ResultSummary);

        var deleted = await store.DeleteTaskAsync(created.TaskId, "u-1", CancellationToken.None);

        Assert.True(deleted);
        Assert.Null(await store.GetTaskAsync(created.TaskId, "u-1", CancellationToken.None));    }

    [Fact]
    public async Task TaskLifecycle_ConfigOnlyRunBecomesConfigured()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);

        var created = await store.AddTaskAsync(new AgentTaskCreate(
            UserId: "u-1",
            AgentId: "jarvis",
            Title: "Config task",
            Description: "Create a skill and schedule"), CancellationToken.None);

        await store.MarkTaskDispatchedAsync(created.TaskId, "u-1", CancellationToken.None);

        var run = await store.AddRunAsync(new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.Web,
            Status: RunStatus.Running,
            CreatedAt: DateTimeOffset.UtcNow,
            StartedAt: DateTimeOffset.UtcNow,
            CorrelationId: AgentTaskCorrelation.Build(created.TaskId)), CancellationToken.None);

        await store.AddRunStepAsync(new RunStep(
            StepId: string.Empty,
            RunId: run.RunId,
            StepOrder: 1,
            StepType: RunStepType.ToolCallCompleted,
            Status: "completed",
            Name: "settings_write",
            Input: "{\"resourceType\":\"skill\",\"name\":\"weather-digest\",\"description\":\"Weather digest\",\"markdown\":\"# Skill\"}",
            Output: "{\"resourceType\":\"skill\",\"skill\":{\"name\":\"weather-digest\"}}",
            StartedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        await store.AddRunStepAsync(new RunStep(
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

        await store.AddRunStepAsync(new RunStep(
            StepId: string.Empty,
            RunId: run.RunId,
            StepOrder: 3,
            StepType: RunStepType.FinalResponseStored,
            Status: "completed",
            Name: "final-response",
            Input: null,
            Output: "Configured the requested automation.",
            StartedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        await store.UpdateRunAsync(run.RunId, new RunUpdate(
            Status: RunStatus.Completed,
            StartedAt: run.StartedAt,
            CompletedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        var configured = await store.GetTaskAsync(created.TaskId, "u-1", CancellationToken.None);

        Assert.NotNull(configured);
        Assert.Equal(AgentTaskStatus.Configured, configured!.Status);
        Assert.Equal("Configured the requested automation.", configured.ResultSummary);    }

    [Fact]
    public async Task DeleteTaskAsync_AllowsBacklogTasks_ButRejectsActiveTasks()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("session");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(databaseConnection)
            .Options;

        await using var dbContext = new SessionDbContext(options);
        await dbContext.Database.MigrateAsync();

        var store = new SessionStore(dbContext);

        var backlog = await store.AddTaskAsync(new AgentTaskCreate(
            UserId: "u-1",
            AgentId: "jarvis",
            Title: "Delete draft",
            Description: "Remove this backlog task"), CancellationToken.None);

        var deletedBacklog = await store.DeleteTaskAsync(backlog.TaskId, "u-1", CancellationToken.None);

        Assert.True(deletedBacklog);
        Assert.Null(await store.GetTaskAsync(backlog.TaskId, "u-1", CancellationToken.None));

        var active = await store.AddTaskAsync(new AgentTaskCreate(
            UserId: "u-1",
            AgentId: "jarvis",
            Title: "Queued task",
            Description: "This task should remain"), CancellationToken.None);

        await store.MarkTaskDispatchedAsync(active.TaskId, "u-1", CancellationToken.None);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteTaskAsync(active.TaskId, "u-1", CancellationToken.None));

        Assert.Equal("Only backlog, configured, done, or failed tasks can be deleted.", error.Message);
        Assert.NotNull(await store.GetTaskAsync(active.TaskId, "u-1", CancellationToken.None));    }
}
