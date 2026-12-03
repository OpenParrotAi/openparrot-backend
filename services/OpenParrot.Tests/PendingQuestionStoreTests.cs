using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Services.Tools.Question;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

/// <summary>
/// Durable user_question store behavior: questions are created together with
/// their notification, never expire, and only leave Pending through a single
/// conditional transition (answer / dismiss / cancel).
/// </summary>
[Collection("postgres")]
public sealed class PendingQuestionStoreTests(PostgresFixture postgres) : IAsyncLifetime
{
    private SessionDbContext _dbContext = null!;
    private SessionStore _store = null!;

    public async Task InitializeAsync()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("pending-question");
        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        _dbContext = new SessionDbContext(options);
        await _dbContext.Database.MigrateAsync();
        _store = new SessionStore(_dbContext);
    }

    public async Task DisposeAsync()
    {
        await _dbContext.DisposeAsync();
    }

    private static PendingQuestionCreate NewCreate(string questionId = "q-1", string runId = "run-1", string? correlationId = null)
        => new(
            QuestionId: questionId,
            RunId: runId,
            ToolCallId: "tc-1",
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Questions: [new QuestionDescriptor("Confirm", "Proceed?", "single", [new QuestionOption("Yes", null), new QuestionOption("No", null)], false)],
            CorrelationId: correlationId,
            AskingAgentDisplayName: "Jarvis");

    [Fact]
    public async Task Create_PersistsRowAndUserQuestionNotification()
    {
        var record = await _store.CreatePendingQuestionAsync(NewCreate(), CancellationToken.None);

        Assert.Equal(PendingQuestionState.Pending, record.State);
        Assert.Equal("user-question-q-1", record.NotificationId);
        Assert.Equal("Jarvis", record.AskingAgentDisplayName);
        Assert.Single(record.Questions);

        var notifications = await _store.ListNotificationsAsync("u-1", 10, unreadOnly: false, CancellationToken.None);
        var notification = Assert.Single(notifications.Notifications);
        Assert.Equal("user-question-q-1", notification.NotificationId);
        Assert.Equal("user_question", notification.Source);
        Assert.Null(notification.ReadAt);
        Assert.Equal("run-1", notification.RunId);
        Assert.Equal("Question from Jarvis: Confirm", notification.Title);
        Assert.Contains("Proceed?", notification.MetadataJson);
        Assert.Contains("q-1", notification.MetadataJson);
    }

    [Fact]
    public async Task Create_DelegatedQuestion_PreservesChildAndRoutesNotificationThroughOwner()
    {
        var record = await _store.CreatePendingQuestionAsync(
            NewCreate() with { AgentId = "researcher", OwnerAgentId = "jarvis", AskingAgentDisplayName = "Researcher" },
            CancellationToken.None);

        Assert.Equal("researcher", record.AgentId);
        Assert.Equal("Researcher", record.AskingAgentDisplayName);
        Assert.Equal("jarvis", record.OwnerAgentId);

        var notifications = await _store.ListNotificationsAsync("u-1", 10, unreadOnly: false, CancellationToken.None);
        var notification = Assert.Single(notifications.Notifications);
        Assert.Equal("jarvis", notification.AgentId);
        Assert.Equal("Question from Researcher: Confirm", notification.Title);
        Assert.Contains("\"agentId\":\"jarvis\"", notification.MetadataJson);
        Assert.Contains("\"askingAgentId\":\"researcher\"", notification.MetadataJson);
        Assert.Contains("\"askingAgentDisplayName\":\"Researcher\"", notification.MetadataJson);
        Assert.Contains("\"ownerAgentId\":\"jarvis\"", notification.MetadataJson);

        var ownerInbox = await _store.ListPendingQuestionsAsync(
            "u-1", "jarvis", PendingQuestionState.Pending, 10, CancellationToken.None);
        Assert.Single(ownerInbox);
        var childInbox = await _store.ListPendingQuestionsAsync(
            "u-1", "researcher", PendingQuestionState.Pending, 10, CancellationToken.None);
        Assert.Empty(childInbox);
    }

    [Fact]
    public async Task List_LegacyNullOwner_FallsBackToAskingAgent()
    {
        await _store.CreatePendingQuestionAsync(NewCreate(), CancellationToken.None);

        var inbox = await _store.ListPendingQuestionsAsync(
            "u-1", "jarvis", PendingQuestionState.Pending, 10, CancellationToken.None);

        Assert.Single(inbox);
        Assert.Null(inbox[0].OwnerAgentId);
    }

    [Fact]
    public async Task Create_LegacyNullDisplayName_FallsBackToAskingAgentId()
    {
        var record = await _store.CreatePendingQuestionAsync(
            NewCreate() with { AskingAgentDisplayName = null },
            CancellationToken.None);

        Assert.Null(record.AskingAgentDisplayName);
        var notifications = await _store.ListNotificationsAsync("u-1", 10, unreadOnly: false, CancellationToken.None);
        var notification = Assert.Single(notifications.Notifications);
        Assert.Equal("Question from jarvis: Confirm", notification.Title);
        Assert.DoesNotContain("askingAgentDisplayName", notification.MetadataJson);
    }

    [Fact]
    public async Task Create_IsIdempotentOnQuestionId()
    {
        var first = await _store.CreatePendingQuestionAsync(NewCreate(), CancellationToken.None);
        var second = await _store.CreatePendingQuestionAsync(NewCreate(), CancellationToken.None);

        Assert.Equal(first.QuestionId, second.QuestionId);
        Assert.Equal(1, await _dbContext.PendingQuestions.CountAsync());
        Assert.Equal(1, await _dbContext.UserNotifications.CountAsync());
    }

    [Fact]
    public async Task Resolve_IsConditional_SecondResolutionLoses()
    {
        await _store.CreatePendingQuestionAsync(NewCreate(), CancellationToken.None);

        var answered = await _store.TryResolvePendingQuestionAsync(
            "q-1",
            new PendingQuestionResolveRequest(PendingQuestionState.Answered, [new UserQuestionAnswer("Confirm", ["Yes"], null)]),
            CancellationToken.None);
        Assert.NotNull(answered);
        Assert.Equal(PendingQuestionState.Answered, answered!.State);
        Assert.NotNull(answered.ResolvedAt);
        Assert.Equal("Yes", answered.Answers!.Single().SelectedLabels.Single());

        var dismissed = await _store.TryResolvePendingQuestionAsync(
            "q-1",
            new PendingQuestionResolveRequest(PendingQuestionState.Dismissed),
            CancellationToken.None);
        Assert.Null(dismissed);

        // The linked notification is superseded (marked read) by the resolution.
        var notifications = await _store.ListNotificationsAsync("u-1", 10, unreadOnly: false, CancellationToken.None);
        Assert.NotNull(notifications.Notifications.Single().ReadAt);
        Assert.Equal(0, notifications.UnreadCount);
    }

    [Fact]
    public async Task Resolve_RejectsPendingAsTargetState()
    {
        await _store.CreatePendingQuestionAsync(NewCreate(), CancellationToken.None);
        var result = await _store.TryResolvePendingQuestionAsync(
            "q-1",
            new PendingQuestionResolveRequest(PendingQuestionState.Pending),
            CancellationToken.None);
        Assert.Null(result);

        var record = await _store.GetPendingQuestionAsync("q-1", CancellationToken.None);
        Assert.Equal(PendingQuestionState.Pending, record!.State);
    }

    [Fact]
    public async Task MarkSuspended_SetsSuspendedAt_OnlyWhilePending()
    {
        await _store.CreatePendingQuestionAsync(NewCreate(), CancellationToken.None);

        var suspended = await _store.MarkPendingQuestionSuspendedAsync("q-1", CancellationToken.None);
        Assert.NotNull(suspended!.SuspendedAt);

        await _store.TryResolvePendingQuestionAsync(
            "q-1",
            new PendingQuestionResolveRequest(PendingQuestionState.Cancelled),
            CancellationToken.None);
        Assert.Null(await _store.MarkPendingQuestionSuspendedAsync("q-1", CancellationToken.None));
    }

    [Fact]
    public async Task List_FiltersByStateAndOrdersOldestFirst()
    {
        await _store.CreatePendingQuestionAsync(NewCreate("q-old", "run-1"), CancellationToken.None);
        await _store.CreatePendingQuestionAsync(NewCreate("q-new", "run-2"), CancellationToken.None);
        await _store.CreatePendingQuestionAsync(NewCreate("q-done", "run-3"), CancellationToken.None);
        await _store.TryResolvePendingQuestionAsync(
            "q-done",
            new PendingQuestionResolveRequest(PendingQuestionState.Answered, []),
            CancellationToken.None);

        var pending = await _store.ListPendingQuestionsAsync("u-1", agentId: null, PendingQuestionState.Pending, 50, CancellationToken.None);
        Assert.Equal(["q-old", "q-new"], pending.Select(x => x.QuestionId).ToArray());

        var firstPage = await _store.ListPendingQuestionsAsync(
            "u-1", agentId: null, PendingQuestionState.Pending, 1, cursor: null, cancellationToken: CancellationToken.None);
        Assert.Equal("q-old", Assert.Single(firstPage.Items).QuestionId);
        Assert.False(string.IsNullOrWhiteSpace(firstPage.NextCursor));
        var secondPage = await _store.ListPendingQuestionsAsync(
            "u-1", agentId: null, PendingQuestionState.Pending, 1, firstPage.NextCursor, CancellationToken.None);
        Assert.Equal("q-new", Assert.Single(secondPage.Items).QuestionId);
        Assert.Null(secondPage.NextCursor);

        var all = await _store.ListPendingQuestionsAsync("u-1", agentId: null, state: null, 50, CancellationToken.None);
        Assert.Equal(3, all.Count);
    }

    [Fact]
    public async Task List_FiltersByWorkflowPlan_WithoutRequiringUserId()
    {
        await _store.CreatePendingQuestionAsync(
            NewCreate("q-plan-a") with { WorkflowPlanId = "plan-A", RunId = "run-a" },
            CancellationToken.None);
        await _store.CreatePendingQuestionAsync(
            NewCreate("q-plan-b") with { WorkflowPlanId = "plan-B", RunId = "run-b" },
            CancellationToken.None);
        await _store.CreatePendingQuestionAsync(
            NewCreate("q-no-plan") with { RunId = "run-c" },
            CancellationToken.None);

        var planQuestions = await _store.ListPendingQuestionsAsync(
            userId: null, agentId: null, PendingQuestionState.Pending, 50, CancellationToken.None, workflowPlanId: "plan-A");
        Assert.Equal(["q-plan-a"], planQuestions.Select(x => x.QuestionId).ToArray());

        // Both filters combine.
        var combined = await _store.ListPendingQuestionsAsync(
            userId: "u-1", agentId: null, PendingQuestionState.Pending, 50, CancellationToken.None, workflowPlanId: "plan-B");
        Assert.Equal(["q-plan-b"], combined.Select(x => x.QuestionId).ToArray());

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await _store.ListPendingQuestionsAsync(
                userId: null, agentId: null, state: null, 50, CancellationToken.None));
    }

    [Fact]
    public async Task RunWaitingForInput_MapsTaskToWaitingForInput_AndContinuationFlipsItBack()
    {
        var task = await _store.AddTaskAsync(new AgentTaskCreate("u-1", "jarvis", "Do a thing", "Details"), CancellationToken.None);
        var correlationId = AgentTaskCorrelation.Build(task.TaskId);

        var run = await _store.AddRunAsync(new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Status: RunStatus.Running,
            CreatedAt: default,
            StartedAt: DateTimeOffset.UtcNow,
            CorrelationId: correlationId), CancellationToken.None);

        await _store.UpdateRunAsync(run.RunId, new RunUpdate(Status: RunStatus.WaitingForInput), CancellationToken.None);

        var waiting = await _store.GetTaskAsync(task.TaskId, "u-1", CancellationToken.None);
        Assert.Equal(AgentTaskStatus.WaitingForInput, waiting!.Status);
        Assert.Null(waiting.FinishedAt);
        Assert.Null(waiting.FailureReason);

        // The continuation run reuses the correlation id and flips the task back.
        await _store.AddRunAsync(new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Status: RunStatus.Running,
            CreatedAt: default,
            StartedAt: DateTimeOffset.UtcNow,
            CorrelationId: correlationId), CancellationToken.None);

        var resumed = await _store.GetTaskAsync(task.TaskId, "u-1", CancellationToken.None);
        Assert.Equal(AgentTaskStatus.InProgress, resumed!.Status);
    }

    [Fact]
    public async Task CancelledWaitingRun_MapsCorrelatedTaskToFailed()
    {
        var task = await _store.AddTaskAsync(new AgentTaskCreate("u-1", "jarvis", "Do a thing", "Details"), CancellationToken.None);
        var run = await _store.AddRunAsync(new Run(
            RunId: string.Empty,
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.Web,
            Status: RunStatus.Running,
            CreatedAt: default,
            StartedAt: DateTimeOffset.UtcNow,
            CorrelationId: AgentTaskCorrelation.Build(task.TaskId)), CancellationToken.None);

        await _store.UpdateRunAsync(run.RunId, new RunUpdate(Status: RunStatus.WaitingForInput), CancellationToken.None);
        await _store.UpdateRunAsync(run.RunId, new RunUpdate(
            Status: RunStatus.Failed,
            CompletedAt: DateTimeOffset.UtcNow,
            FailureReason: "cancelled_by_user"), CancellationToken.None);

        var cancelled = await _store.GetTaskAsync(task.TaskId, "u-1", CancellationToken.None);
        Assert.Equal(AgentTaskStatus.Failed, cancelled!.Status);
        Assert.Equal("cancelled_by_user", cancelled.FailureReason);
        Assert.NotNull(cancelled.FinishedAt);
    }

    [Fact]
    public async Task RetentionCleanup_DeletesResolvedQuestions_ButNeverPendingOnes()
    {
        await _store.CreatePendingQuestionAsync(NewCreate("q-pending", "run-1"), CancellationToken.None);
        await _store.CreatePendingQuestionAsync(NewCreate("q-resolved", "run-2"), CancellationToken.None);
        await _store.TryResolvePendingQuestionAsync(
            "q-resolved",
            new PendingQuestionResolveRequest(PendingQuestionState.Answered, []),
            CancellationToken.None);

        // Cutoff in the future: everything qualifies by age, but Pending must survive.
        await _store.CleanupExpiredHistoryAsync(DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None);

        Assert.NotNull(await _store.GetPendingQuestionAsync("q-pending", CancellationToken.None));
        Assert.Null(await _store.GetPendingQuestionAsync("q-resolved", CancellationToken.None));
    }

    [Fact]
    public void ContinuationMessage_EmbedsQuestionsAndAnswers()
    {
        var record = new PendingQuestionRecord(
            QuestionId: "q-1",
            RunId: "run-1",
            ToolCallId: "tc-1",
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            Questions:
            [
                new QuestionDescriptor("Confirm", "Proceed with the deployment?", "single", [new QuestionOption("Yes", null)], false),
                new QuestionDescriptor("Notes", "Anything else?", "open", null, false)
            ],
            State: PendingQuestionState.Answered,
            CreatedAt: DateTimeOffset.UtcNow);

        var answered = UserQuestionContinuationMessageBuilder.BuildAnswered(record,
        [
            new UserQuestionAnswer("Confirm", ["Yes"], null),
            new UserQuestionAnswer("Notes", [], "Ship it tonight")
        ]);

        Assert.Contains("Proceed with the deployment?", answered);
        Assert.Contains("Yes", answered);
        Assert.Contains("Ship it tonight", answered);
        Assert.Contains("route-prompts/v2:QuestionAnswered", answered);
        Assert.Contains("Do not ask the same questions again", answered);
        Assert.DoesNotContain("[System]", answered, StringComparison.Ordinal);

        var dismissed = UserQuestionContinuationMessageBuilder.BuildDismissed(record);
        Assert.Contains("skip", dismissed);
        Assert.Contains("reasonable assumptions", dismissed);
        Assert.Contains("Proceed with the deployment?", dismissed);
        Assert.Contains("route-prompts/v2:QuestionSkipped", dismissed);
        Assert.DoesNotContain("[System]", dismissed, StringComparison.Ordinal);
    }
}
