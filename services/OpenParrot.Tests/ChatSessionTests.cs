using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class ChatSessionTests(PostgresFixture postgres)
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private async Task<SessionDbContext> DatabaseAsync()
    {
        var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("chats")).Options);
        await db.Database.MigrateAsync();
        return db;
    }
    private static SessionMessage Message(string chat, string content = "Hello", string user = "user") =>
        new("", user, content, ChannelKind.App, DateTimeOffset.UtcNow, Role: SessionMessageRole.User, Kind: SessionMessageKind.User, ChatSessionId: chat);

    [Fact]
    public async Task SessionsIsolateHistoryAndMetricsAndPreserveManualTitles()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var a = await store.CreateChatAsync("agent", "user", Ct);
        var b = await store.CreateChatAsync("agent", "user", Ct);
        await store.AddMessageAsync("agent", Message(a.ChatSessionId, "  One\n  topic  "), Ct);
        await store.AddMessageAsync("agent", Message(b.ChatSessionId, "Second topic"), Ct);
        await store.RenameChatAsync("agent", "user", a.ChatSessionId, "  Manual title  ", Ct);
        await store.AddMessageAsync("agent", Message(a.ChatSessionId, "Another message"), Ct);
        await store.UpsertHistoryMetricsAsync("agent", new("user", ChannelKind.App, 200, 100, true, DateTimeOffset.UtcNow, ChatSessionId: a.ChatSessionId), Ct);
        Assert.Equal(2, (await store.GetMessagesAsync("agent", "user", ChannelKind.App, 20, null, Ct, a.ChatSessionId)).Count);
        var other = Assert.Single(await store.GetMessagesAsync("agent", "user", ChannelKind.App, 20, null, Ct, b.ChatSessionId));
        Assert.Equal("Second topic", other.Content);
        Assert.Null(other.ChatHistoryInputTokens);
        Assert.Equal("Manual title", (await store.ListChatsAsync("agent", "user", 10, null, Ct)).Items.Single(x => x.ChatSessionId == a.ChatSessionId).Title);
        Assert.Empty((await store.ListChatsAsync("agent", "other", 10, null, Ct)).Items);
        Assert.Equal(404, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.GetMessagesAsync("agent", "other", ChannelKind.App, 20, null, Ct, a.ChatSessionId))).StatusCode);
        Assert.Equal(404, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.RenameChatAsync("other-agent", "user", a.ChatSessionId, "X", Ct))).StatusCode);
    }

    [Fact]
    public async Task AutomaticTitleNormalizesWhitespaceAndDoesNotSplitUnicode()
    {
        Assert.Equal("A short title", SessionStore.GenerateChatTitle("  A\n short\t title  "));
        var title = SessionStore.GenerateChatTitle(string.Concat(Enumerable.Repeat("😀", 80)));
        Assert.Equal(60, title.EnumerateRunes().Count());
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var chat = await store.CreateChatAsync("agent", "user", Ct);
        await store.AddMessageAsync("agent", Message(chat.ChatSessionId, "") with { Attachments = [new MessageAttachment("file", AttachmentKind.Document, "text/plain", "", "a.txt", 0)] }, Ct);
        Assert.Equal("New chat", (await store.ListChatsAsync("agent", "user", 10, null, Ct)).Items[0].Title);
        await store.AddMessageAsync("agent", Message(chat.ChatSessionId, "First text"), Ct);
        await store.AddMessageAsync("agent", Message(chat.ChatSessionId, "Second text"), Ct);
        Assert.Equal("First text", (await store.ListChatsAsync("agent", "user", 10, null, Ct)).Items[0].Title);
        await Assert.ThrowsAsync<BadHttpRequestException>(() => store.RenameChatAsync("agent", "user", chat.ChatSessionId, " ", Ct));
        await Assert.ThrowsAsync<BadHttpRequestException>(() => store.RenameChatAsync("agent", "user", chat.ChatSessionId, new string('a', 121), Ct));
    }

    [Fact]
    public async Task DeletingPairUpdatesTitleAndRemovesSavedContextAndMetrics()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var chat = await store.CreateChatAsync("agent", "user", Ct);
        var firstQuestion = await store.AddMessageAsync("agent", Message(chat.ChatSessionId, "First question") with { RunId = "run-1" }, Ct);
        var firstAnswer = await store.AddMessageAsync("agent", new SessionMessage("", "user", "First answer", ChannelKind.App,
            DateTimeOffset.UtcNow, "run-1", SessionMessageRole.Assistant, SessionMessageKind.Assistant, ChatSessionId: chat.ChatSessionId), Ct);
        await store.AddMessageAsync("agent", Message(chat.ChatSessionId, "Second question") with { RunId = "run-2" }, Ct);
        await store.AddMessageAsync("agent", new SessionMessage("", "user", "Second answer", ChannelKind.App,
            DateTimeOffset.UtcNow, "run-2", SessionMessageRole.Assistant, SessionMessageKind.Assistant, ChatSessionId: chat.ChatSessionId), Ct);
        await store.UpsertHistoryMetricsAsync("agent", new("user", ChannelKind.App, 200, 100, false,
            DateTimeOffset.UtcNow, ChatSessionId: chat.ChatSessionId), Ct);
        db.SessionContextCheckpoints.Add(new SessionContextCheckpointEntity {
            ChatSessionId = chat.ChatSessionId, AgentId = "agent", UserId = "user", Channel = (int)ChannelKind.App,
            Summary = "First question and answer", CompactedThroughSequence = await db.Messages.Where(x => x.MessageId == firstAnswer.MessageId).Select(x => x.Id).SingleAsync(Ct),
            SourceOperationId = "old-compression", UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(Ct);

        await store.DeleteMessagePairAsync("agent", "user", chat.ChatSessionId, firstAnswer.MessageId, Ct);

        var messages = await store.GetMessagesAsync("agent", "user", ChannelKind.App, 20, null, Ct, chat.ChatSessionId);
        Assert.Equal(["Second question", "Second answer"], messages.Select(x => x.Content));
        Assert.All(messages, x => Assert.Null(x.ChatHistoryInputTokens));
        var context = await store.GetModelContextAsync("agent", "user", ChannelKind.App, 20, Ct, chat.ChatSessionId);
        Assert.Null(context.Summary);
        Assert.Equal(2, context.Messages.Count);
        Assert.Equal("Second question", (await store.ListChatsAsync("agent", "user", 10, null, Ct)).Items.Single().Title);
        Assert.DoesNotContain(await db.Messages.ToListAsync(Ct), x => x.MessageId == firstQuestion.MessageId);
        await store.DeleteMessagePairAsync("agent", "user", chat.ChatSessionId, messages[0].MessageId, Ct);
        Assert.Empty(await store.GetMessagesAsync("agent", "user", ChannelKind.App, 20, null, Ct, chat.ChatSessionId));
        Assert.Equal("New chat", (await store.ListChatsAsync("agent", "user", 10, null, Ct)).Items.Single().Title);
    }

    [Fact]
    public async Task DeletingPairRejectsForeignMissingIncompleteAndComplexRuns()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var chat = await store.CreateChatAsync("agent", "user", Ct);
        var question = await store.AddMessageAsync("agent", Message(chat.ChatSessionId) with { RunId = "run-1" }, Ct);
        Assert.Equal(404, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.DeleteMessagePairAsync("agent", "other", chat.ChatSessionId, question.MessageId, Ct))).StatusCode);
        Assert.Equal(404, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.DeleteMessagePairAsync("agent", "user", chat.ChatSessionId, "missing", Ct))).StatusCode);
        Assert.Equal(400, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.DeleteMessagePairAsync("agent", "user", chat.ChatSessionId, " ", Ct))).StatusCode);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.DeleteMessagePairAsync("agent", "user", chat.ChatSessionId, question.MessageId, Ct))).StatusCode);
        await store.AddMessageAsync("agent", new SessionMessage("", "user", "Answer", ChannelKind.App,
            DateTimeOffset.UtcNow, "run-1", SessionMessageRole.Assistant, SessionMessageKind.Assistant, ChatSessionId: chat.ChatSessionId), Ct);
        await store.AddMessageAsync("agent", new SessionMessage("", "user", "More", ChannelKind.App,
            DateTimeOffset.UtcNow, "run-1", SessionMessageRole.Assistant, SessionMessageKind.Assistant, ChatSessionId: chat.ChatSessionId), Ct);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.DeleteMessagePairAsync("agent", "user", chat.ChatSessionId, question.MessageId, Ct))).StatusCode);
        Assert.Equal(3, (await store.GetMessagesAsync("agent", "user", ChannelKind.App, 20, null, Ct, chat.ChatSessionId)).Count);
    }

    [Fact]
    public async Task DeletingPairRejectsActiveRunsAndRespectsManualTitle()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var chat = await store.CreateChatAsync("agent", "user", Ct);
        var question = await store.AddMessageAsync("agent", Message(chat.ChatSessionId, "Private question") with { RunId = "run-1" }, Ct);
        await store.AddMessageAsync("agent", new SessionMessage("", "user", "Answer", ChannelKind.App,
            DateTimeOffset.UtcNow, "run-1", SessionMessageRole.Assistant, SessionMessageKind.Assistant, ChatSessionId: chat.ChatSessionId), Ct);
        await store.RenameChatAsync("agent", "user", chat.ChatSessionId, "Manual", Ct);
        await store.AddRunAsync(new("run-1", "agent", "user", ChannelKind.App, RunStatus.Running,
            DateTimeOffset.UtcNow, ChatSessionId: chat.ChatSessionId), Ct);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.DeleteMessagePairAsync("agent", "user", chat.ChatSessionId, question.MessageId, Ct))).StatusCode);
        await store.UpdateRunAsync("run-1", new(RunStatus.Completed, CompletedAt: DateTimeOffset.UtcNow), Ct);
        await store.DeleteMessagePairAsync("agent", "user", chat.ChatSessionId, question.MessageId, Ct);
        Assert.Empty(await store.GetMessagesAsync("agent", "user", ChannelKind.App, 20, null, Ct, chat.ChatSessionId));
        Assert.Equal("Manual", (await store.ListChatsAsync("agent", "user", 10, null, Ct)).Items.Single().Title);
    }

    [Fact]
    public async Task DeleteRejectsActiveRunsAndLateWritesAndRecreatesOnlyLegacyDefault()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var id = (await store.ResolveChatIdAsync("agent", "user", ChannelKind.App, null, true, Ct))!;
        await store.AddRunAsync(new("run", "agent", "user", ChannelKind.App, RunStatus.Running, DateTimeOffset.UtcNow, ChatSessionId: id), Ct);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.DeleteChatAsync("agent", "user", id, Ct))).StatusCode);
        await store.UpdateRunAsync("run", new(RunStatus.Completed, CompletedAt: DateTimeOffset.UtcNow), Ct);
        await store.DeleteChatAsync("agent", "user", id, Ct);
        Assert.Empty((await store.ListChatsAsync("agent", "user", 10, null, Ct)).Items);
        await Assert.ThrowsAsync<BadHttpRequestException>(() => store.AddMessageAsync("agent", Message(id), Ct));
        await Assert.ThrowsAsync<BadHttpRequestException>(() => store.AddMessageAsync("agent", Message(id) with { ChatSessionId = null, RunId = "run" }, Ct));
        Assert.Null(await store.ResolveChatIdAsync("agent", "user", ChannelKind.App, null, false, Ct));
        var replacement = await store.ResolveChatIdAsync("agent", "user", ChannelKind.App, null, true, Ct);
        Assert.NotEqual(id, replacement);
        Assert.NotNull(await store.GetRunAsync("run", Ct));
    }

    [Fact]
    public async Task DelegatedQuestionsKeepOriginChatAndCannotBeWrittenAfterDeletion()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var chat = await store.CreateChatAsync("owner", "user", Ct);
        var other = await store.CreateChatAsync("owner", "user", Ct);
        await store.AddRunAsync(new("child-run", "child", "user", ChannelKind.App, RunStatus.Completed, DateTimeOffset.UtcNow, ChatSessionId: chat.ChatSessionId), Ct);
        var request = new PendingQuestionCreate("question", "child-run", "tool", "child", "user", ChannelKind.App, [], OwnerAgentId: "owner");
        var question = await store.CreatePendingQuestionAsync(request, Ct);
        Assert.Equal(chat.ChatSessionId, question.ChatSessionId);
        await Assert.ThrowsAsync<HistoryCompressionConflictException>(() => store.BeginHistoryCompressionAsync("owner", new("user", ChannelKind.App, "pending-compression", DateTimeOffset.UtcNow, ChatSessionId: chat.ChatSessionId), Ct));
        var list = await store.ListChatsAsync("owner", "user", 10, null, Ct);
        Assert.True(list.Items.Single(x => x.ChatSessionId == chat.ChatSessionId).HasPendingQuestion);
        Assert.False(list.Items.Single(x => x.ChatSessionId == other.ChatSessionId).HasPendingQuestion);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.DeleteChatAsync("owner", "user", chat.ChatSessionId, Ct))).StatusCode);
        await store.DeleteChatAsync("owner", "user", other.ChatSessionId, Ct);
        await store.AddRunAsync(new("late-run", "child", "user", ChannelKind.App, RunStatus.Completed, DateTimeOffset.UtcNow, ChatSessionId: chat.ChatSessionId), Ct);
        await db.PendingQuestions.Where(x => x.QuestionId == "question").ExecuteDeleteAsync();
        await store.DeleteChatAsync("owner", "user", chat.ChatSessionId, Ct);
        Assert.Equal(404, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.CreatePendingQuestionAsync(request with { QuestionId = "late", RunId = "late-run" }, Ct))).StatusCode);
    }

    [Fact]
    public async Task ListPaginatesAndResetTouchesOnlySelectedChat()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var a = await store.CreateChatAsync("agent", "user", Ct);
        var b = await store.CreateChatAsync("agent", "user", Ct);
        await store.AddMessageAsync("agent", Message(a.ChatSessionId), Ct);
        await store.AddMessageAsync("agent", Message(b.ChatSessionId), Ct);
        var first = await store.ListChatsAsync("agent", "user", 1, null, Ct);
        var second = await store.ListChatsAsync("agent", "user", 1, first.NextCursor, Ct);
        Assert.NotEqual(Assert.Single(first.Items).ChatSessionId, Assert.Single(second.Items).ChatSessionId);
        await store.ClearMessagesAsync("agent", "user", ChannelKind.App, Ct, a.ChatSessionId);
        Assert.Empty(await store.GetMessagesAsync("agent", "user", ChannelKind.App, 10, null, Ct, a.ChatSessionId));
        Assert.Single(await store.GetMessagesAsync("agent", "user", ChannelKind.App, 10, null, Ct, b.ChatSessionId));
    }

    [Fact]
    public async Task MigrationPreservesExistingTranscriptAsDefault()
    {
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("legacychats")).Options;
        await using var db = new SessionDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync("20260901154215_InitialV210");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "SessionMessages" ("MessageId", "AgentId", "UserId", "Content", "Role", "Kind", "Channel", "Timestamp")
            VALUES ('old', 'agent', 'user', 'Previous message', 0, 0, 1, CURRENT_TIMESTAMP);
            INSERT INTO "SessionContextCheckpoints" ("AgentId", "UserId", "Channel", "Summary", "CompactedThroughSequence", "SourceOperationId", "UpdatedAt")
            VALUES ('agent', 'user', 1, 'Existing summary', 0, 'old-compression', CURRENT_TIMESTAMP);
            INSERT INTO "SessionHistoryMetrics" ("AgentId", "UserId", "Channel", "InputTokens", "WarningThreshold", "WarnForChatHistorySize", "ObservedAt")
            VALUES ('agent', 'user', 1, 123, 1000, false, CURRENT_TIMESTAMP);
            INSERT INTO "PendingQuestions" ("QuestionId", "RunId", "ToolCallId", "AgentId", "OwnerAgentId", "UserId", "Channel", "QuestionsJson", "State", "CreatedAt")
            VALUES ('old-question', 'child-run', 'call', 'child', 'agent', 'user', 1, '[]', 0, CURRENT_TIMESTAMP);
            """);
        await db.Database.MigrateAsync();
        var store = new SessionStore(db);
        var chat = Assert.Single((await store.ListChatsAsync("agent", "user", 10, null, Ct)).Items);
        Assert.Equal("Previous chat", chat.Title);
        Assert.Equal("Existing summary", (await store.GetModelContextAsync("agent", "user", ChannelKind.App, 10, Ct)).Summary);
        Assert.Equal(chat.ChatSessionId, (await db.SessionHistoryMetrics.SingleAsync()).ChatSessionId);
        Assert.Equal(chat.ChatSessionId, (await store.GetPendingQuestionAsync("old-question", Ct))!.ChatSessionId);
        Assert.Equal("Previous message", Assert.Single(await store.GetMessagesAsync("agent", "user", ChannelKind.App, 10, null, Ct)).Content);
        await store.AddMessageAsync("agent", Message(chat.ChatSessionId, "New message"), Ct);
        Assert.Equal("Previous chat", (await store.ListChatsAsync("agent", "user", 10, null, Ct)).Items[0].Title);
    }

    [Fact]
    public async Task RouteRoundTripAndDeletionGateProtectQueuedAndDequeuedWork()
    {
        var options = new DbContextOptionsBuilder<RouteDbContext>().UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("chatroutes")).Options;
        await using var db = new RouteDbContext(options);
        await db.Database.MigrateAsync();
        var queue = new RouteQueue(db);
        var request = new AgentRequest("agent", "user", "hello", ChannelKind.App, DateTimeOffset.UtcNow, ChatSessionId: "chat-a");
        await queue.EnqueueAsync(request, Ct);
        var gate = new HistoryCompressionGateRequest("agent", "user", ChannelKind.App, "delete-a", "chat-a");
        await Assert.ThrowsAsync<RouteScopeLockedException>(() => queue.AcquireCompressionGateAsync(gate, Ct));
        var work = (await queue.DequeueNextAnyAsync(Ct))!;
        Assert.Equal("chat-a", work.Request.ChatSessionId);
        await Assert.ThrowsAsync<RouteScopeLockedException>(() => queue.AcquireCompressionGateAsync(gate, Ct));
        await queue.CompleteChatActivityAsync(work.QueueItemId, Ct);
        await queue.AcquireCompressionGateAsync(gate, Ct);
        await Assert.ThrowsAsync<RouteScopeLockedException>(() => queue.EnqueueAsync(request, Ct));
        await queue.EnqueueAsync(request with { ChatSessionId = "chat-b" }, Ct);
        Assert.Equal("chat-b", (await queue.DequeueNextAnyAsync(Ct))!.Request.ChatSessionId);
    }
    [Fact]
    public async Task ConcurrentAdmissionAndDeletionGateCannotBothSucceed()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("chatgate");
        var options = new DbContextOptionsBuilder<RouteDbContext>().UseNpgsql(connection).Options;
        await using (var setup = new RouteDbContext(options)) await setup.Database.MigrateAsync();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Attempt(bool delete)
        {
            await using var db = new RouteDbContext(options);
            var queue = new RouteQueue(db);
            await start.Task;
            try
            {
                if (delete) await queue.AcquireCompressionGateAsync(new("agent", "user", ChannelKind.App, "delete-race", "chat"), Ct);
                else await queue.EnqueueAsync(new("agent", "user", "message", ChannelKind.App, DateTimeOffset.UtcNow, ChatSessionId: "chat"), Ct);
                return true;
            }
            catch (RouteScopeLockedException) { return false; }
        }
        var admission = Attempt(false);
        var deletion = Attempt(true);
        start.SetResult();
        Assert.NotEqual(await admission, await deletion);
    }

    [Fact]
    public async Task CompressionAndModelContextRemainWithinSelectedChat()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var a = await store.CreateChatAsync("agent", "user", Ct);
        var b = await store.CreateChatAsync("agent", "user", Ct);
        for (var turn = 0; turn < 6; turn++)
        {
            await store.AddMessageAsync("agent", Message(a.ChatSessionId, $"question {turn}"), Ct);
            await store.AddMessageAsync("agent", Message(a.ChatSessionId, $"answer {turn}") with { Role = SessionMessageRole.Assistant, Kind = SessionMessageKind.Assistant }, Ct);
        }
        await store.AddMessageAsync("agent", Message(b.ChatSessionId, "Other topic"), Ct);
        var operation = await store.BeginHistoryCompressionAsync("agent", new("user", ChannelKind.App, "compression", DateTimeOffset.UtcNow, a.ChatSessionId), Ct);
        Assert.Null(await store.GetCurrentHistoryCompressionAsync("agent", "user", ChannelKind.App, Ct, b.ChatSessionId));
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.DeleteChatAsync("agent", "user", a.ChatSessionId, Ct))).StatusCode);
        await store.CompleteHistoryCompressionAsync(operation.OperationId, new("Summary for A", "test", "model", 20, 10, 15, 4, DateTimeOffset.UtcNow), Ct);
        Assert.Equal("Summary for A", (await store.GetModelContextAsync("agent", "user", ChannelKind.App, 50, Ct, a.ChatSessionId)).Summary);
        var other = await store.GetModelContextAsync("agent", "user", ChannelKind.App, 50, Ct, b.ChatSessionId);
        Assert.Null(other.Summary);
        Assert.Equal("Other topic", Assert.Single(other.Messages).Content);
    }

}
