using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenParrot.Session.Data;
using OpenParrot.Shared.Attachments;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Session.Services;

public sealed record SessionRetentionCleanupResult(
    DateTimeOffset Cutoff,
    DateTimeOffset CleanedAt,
    int DeletedMessageCount,
    int DeletedAuditEventCount,
    int DeletedRunCount,
    int DeletedRunStepCount,
    int DeletedAttachmentFileCount,
    int DeletedUsageCount = 0,
    int DeletedResolvedStateCount = 0,
    int DeletedTaskCount = 0);

public sealed record SessionRetentionCutoffs(
    DateTimeOffset TerminalContent,
    DateTimeOffset ResolvedState,
    DateTimeOffset Audit,
    DateTimeOffset Usage,
    int BatchSize);

public sealed class HistoryCompressionConflictException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

public sealed partial class SessionStore(SessionDbContext dbContext, AuditEventDetailsSanitizer? auditEventDetailsSanitizer = null)
{
    private static readonly int[] TerminalRunStatuses = [(int)RunStatus.Completed, (int)RunStatus.Failed, (int)RunStatus.DeadLettered];
    private static readonly AuditEventDetailsSanitizer DefaultAuditEventDetailsSanitizer = new();
    private static readonly HashSet<string> ConfigurationOnlyToolNames = new(StringComparer.Ordinal)
    {
        "settings_write"
    };

    public Task<UserNotificationListResponse> ListNotificationsAsync(
        string userId, int limit, bool unreadOnly, CancellationToken cancellationToken) =>
        ListNotificationsAsync(userId, limit, null, unreadOnly, cancellationToken);

    public async Task<UserNotificationListResponse> ListNotificationsAsync(string userId, int limit, string? cursor, bool unreadOnly, CancellationToken cancellationToken)
    {
        var baseQuery = dbContext.UserNotifications
            .AsNoTracking()
            .Where(x => x.UserId == userId);

        // Run the two queries sequentially on the shared DbContext. Overlapping them (a non-awaited
        // Count task alongside ToList) is unsupported by Npgsql and throws "a second operation was
        // started on this context".
        var itemsQuery = unreadOnly ? baseQuery.Where(x => x.ReadAt == null) : baseQuery;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!OpaqueSessionCursor.TryDecode(cursor, out var decoded))
                throw new ArgumentException("The pagination cursor is invalid.", nameof(cursor));
            itemsQuery = itemsQuery.Where(x => x.CreatedAt < decoded.Timestamp || (x.CreatedAt == decoded.Timestamp && x.Id < decoded.Id));
        }
        var rows = await itemsQuery
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);
        var unreadCount = await baseQuery.CountAsync(x => x.ReadAt == null, cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var nextCursor = hasMore && rows.Count > 0 ? OpaqueSessionCursor.Encode(rows[^1].CreatedAt, rows[^1].Id) : null;
        return new UserNotificationListResponse(rows.Select(ToNotificationContract).ToArray(), unreadCount, nextCursor);
    }

    public async Task<UserNotificationRecord> AddNotificationAsync(UserNotificationCreate request, CancellationToken cancellationToken)
    {
        var entity = new UserNotificationEntity
        {
            NotificationId = string.IsNullOrWhiteSpace(request.NotificationId) ? Guid.NewGuid().ToString("N") : request.NotificationId.Trim(),
            UserId = request.UserId.Trim(),
            Source = request.Source.Trim().ToLowerInvariant(),
            Severity = request.Severity.Trim().ToLowerInvariant(),
            Title = request.Title.Trim(),
            Message = request.Message.Trim(),
            CreatedAt = request.CreatedAt ?? DateTimeOffset.UtcNow,
            AgentId = NormalizeNullable(request.AgentId),
            TaskId = NormalizeNullable(request.TaskId),
            JobId = NormalizeNullable(request.JobId),
            RunId = NormalizeNullable(request.RunId),
            PlanId = NormalizeNullable(request.PlanId),
            TemplateId = NormalizeNullable(request.TemplateId),
            MetadataJson = NormalizeNullable(request.MetadataJson)
        };

        dbContext.UserNotifications.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToNotificationContract(entity);
    }

    private async Task EnsureChatHistoryWarningNotificationAsync(SessionHistoryMetricEntity metric, string? agentDisplayName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(metric.NotificationId))
        {
            return;
        }

        var existing = await dbContext.UserNotifications
            .SingleOrDefaultAsync(x => x.UserId == metric.UserId && x.NotificationId == metric.NotificationId, cancellationToken);
        if (existing is not null)
        {
            return;
        }

        var displayName = string.IsNullOrWhiteSpace(agentDisplayName)
            ? metric.AgentId
            : agentDisplayName.Trim();
        var message = string.Format(
            CultureInfo.InvariantCulture,
            "The chat with {0} is using about {1:N0} input tokens. Consider refreshing the chat history.",
            displayName,
            metric.InputTokens);

        dbContext.UserNotifications.Add(new UserNotificationEntity
        {
            NotificationId = metric.NotificationId,
            UserId = metric.UserId,
            Source = "session",
            Severity = "warning",
            Title = "Chat history may need a refresh",
            Message = message,
            CreatedAt = DateTimeOffset.UtcNow,
            AgentId = metric.AgentId,
            RunId = NormalizeNullable(metric.RunId),
            MetadataJson = JsonSerializer.Serialize(new
            {
                type = "chat-history-size",
                inputTokens = metric.InputTokens,
                threshold = metric.WarningThreshold,
                channel = ((ChannelKind)metric.Channel).ToString(),
                chatSessionId = metric.ChatSessionId
            }, JsonOptions)
        });
    }

    private static string CreateChatHistoryNotificationId(string agentId, string userId, int channel)
    {
        var raw = $"{agentId}\u001f{userId}\u001f{channel}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return string.Concat("chat-history-size-", Convert.ToHexString(hash).AsSpan(0, 32).ToString().ToLowerInvariant());
    }

    public async Task<UserNotificationRecord?> MarkNotificationReadAsync(string userId, string notificationId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.UserNotifications
            .SingleOrDefaultAsync(x => x.UserId == userId && x.NotificationId == notificationId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        entity.ReadAt ??= DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToNotificationContract(entity);
    }

    public async Task<int> MarkAllNotificationsReadAsync(string userId, CancellationToken cancellationToken)
    {
        var unread = await dbContext.UserNotifications
            .Where(x => x.UserId == userId && x.ReadAt == null)
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var notification in unread)
        {
            notification.ReadAt = now;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return unread.Count;
    }

    public async Task<PendingQuestionRecord> CreatePendingQuestionAsync(PendingQuestionCreate request, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var chatSessionId = request.ChatSessionId ?? await ChatIdForRunAsync(request.RunId, request.UserId, cancellationToken, request.Channel);
        chatSessionId = await ResolveChatIdAsync(request.OwnerAgentId ?? request.AgentId, request.UserId, request.Channel, chatSessionId, true, cancellationToken);
        await LockChatAsync(chatSessionId!, cancellationToken);
        var existing = await dbContext.PendingQuestions
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.QuestionId == request.QuestionId, cancellationToken);
        if (existing is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return ToPendingQuestion(existing);
        }

        var now = DateTimeOffset.UtcNow;
        var notificationId = BuildQuestionNotificationId(request.QuestionId);
        var entity = new PendingQuestionEntity
        {
            ChatSessionId = chatSessionId,
            QuestionId = request.QuestionId.Trim(),
            RunId = request.RunId.Trim(),
            ToolCallId = request.ToolCallId.Trim(),
            AgentId = request.AgentId.Trim(),
            OwnerAgentId = NormalizeNullable(request.OwnerAgentId),
            AskingAgentDisplayName = NormalizeNullable(request.AskingAgentDisplayName),
            UserId = request.UserId.Trim(),
            Channel = (int)request.Channel,
            QuestionsJson = JsonSerializer.Serialize(request.Questions, JsonOptions),
            State = (int)PendingQuestionState.Pending,
            CreatedAt = now,
            CorrelationId = NormalizeNullable(request.CorrelationId),
            WorkflowPlanId = NormalizeNullable(request.WorkflowPlanId),
            WorkflowNodeId = NormalizeNullable(request.WorkflowNodeId),
            JobId = NormalizeNullable(request.JobId),
            NotificationId = notificationId
        };

        var firstQuestion = request.Questions.Count > 0 ? request.Questions[0] : null;
        var askingAgentLabel = entity.AskingAgentDisplayName ?? entity.AgentId;
        var title = Truncate(firstQuestion?.Header is { Length: > 0 } header
            ? $"Question from {askingAgentLabel}: {header}"
            : $"Question from {askingAgentLabel}", 200);
        var preview = Truncate(firstQuestion?.Question ?? "An agent is waiting for your input.", 1000);
        dbContext.UserNotifications.Add(new UserNotificationEntity
        {
            NotificationId = notificationId,
            UserId = entity.UserId,
            Source = "user_question",
            Severity = "info",
            Title = title,
            Message = preview,
            CreatedAt = now,
            AgentId = entity.OwnerAgentId ?? entity.AgentId,
            RunId = entity.RunId,
            JobId = entity.JobId,
            TaskId = AgentTaskCorrelation.TryParse(entity.CorrelationId, out var taskId) ? taskId : null,
            MetadataJson = BuildQuestionNotificationMetadata(entity)
        });

        dbContext.PendingQuestions.Add(entity);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Lost a concurrent-create race on the unique QuestionId index; the winner's row is authoritative.
            await transaction.RollbackAsync(cancellationToken);
            dbContext.ChangeTracker.Clear();
            var winner = await dbContext.PendingQuestions.AsNoTracking()
                .SingleOrDefaultAsync(x => x.QuestionId == request.QuestionId, cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return ToPendingQuestion(winner);
        }

        await transaction.CommitAsync(cancellationToken);
        return ToPendingQuestion(entity);
    }

    public async Task<PendingQuestionRecord?> GetPendingQuestionAsync(string questionId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.PendingQuestions
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.QuestionId == questionId, cancellationToken);
        return entity is null ? null : ToPendingQuestion(entity);
    }

    public async Task<PendingQuestionListResponse> ListPendingQuestionsAsync(
        string? userId,
        string? agentId,
        PendingQuestionState? state,
        int limit,
        string? cursor,
        CancellationToken cancellationToken,
        string? workflowPlanId = null)
    {
        if (string.IsNullOrWhiteSpace(userId) && string.IsNullOrWhiteSpace(workflowPlanId))
        {
            throw new ArgumentException("Either userId or workflowPlanId is required to list pending questions.");
        }

        var query = dbContext.PendingQuestions.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(userId))
        {
            query = query.Where(x => x.UserId == userId);
        }

        if (!string.IsNullOrWhiteSpace(workflowPlanId))
        {
            query = query.Where(x => x.WorkflowPlanId == workflowPlanId);
        }

        if (!string.IsNullOrWhiteSpace(agentId))
        {
            query = query.Where(x => (x.OwnerAgentId ?? x.AgentId) == agentId);
        }

        if (state is not null)
        {
            query = query.Where(x => x.State == (int)state.Value);
        }

        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!OpaqueSessionCursor.TryDecode(cursor, out var decoded))
                throw new ArgumentException("The pagination cursor is invalid.", nameof(cursor));
            query = query.Where(x => x.CreatedAt > decoded.Timestamp || (x.CreatedAt == decoded.Timestamp && x.Id > decoded.Id));
        }

        var rows = await query
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var nextCursor = hasMore && rows.Count > 0 ? OpaqueSessionCursor.Encode(rows[^1].CreatedAt, rows[^1].Id) : null;
        return new PendingQuestionListResponse(rows.Select(ToPendingQuestion).ToArray(), nextCursor);
    }

    public async Task<IReadOnlyList<PendingQuestionRecord>> ListPendingQuestionsAsync(
        string? userId,
        string? agentId,
        PendingQuestionState? state,
        int limit,
        CancellationToken cancellationToken,
        string? workflowPlanId = null) =>
        (await ListPendingQuestionsAsync(userId, agentId, state, limit, null, cancellationToken, workflowPlanId)).Items;

    /// <summary>
    /// Conditionally transitions a question from <see cref="PendingQuestionState.Pending"/>
    /// to the requested state. Returns null when the row is missing or a concurrent
    /// resolver already won the race (caller maps that to 404/409).
    /// </summary>
    public async Task<PendingQuestionRecord?> TryResolvePendingQuestionAsync(
        string questionId,
        PendingQuestionResolveRequest request,
        CancellationToken cancellationToken)
    {
        if (request.State == PendingQuestionState.Pending)
        {
            return null;
        }

        var answersJson = request.Answers is null ? null : JsonSerializer.Serialize(request.Answers, JsonOptions);
        var resolvedAt = DateTimeOffset.UtcNow;

        // Single conditional UPDATE so two concurrent resolutions cannot both win.
        var updated = await dbContext.PendingQuestions
            .Where(x => x.QuestionId == questionId && x.State == (int)PendingQuestionState.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.State, (int)request.State)
                .SetProperty(x => x.ResolvedAt, resolvedAt)
                .SetProperty(x => x.AnswersJson, answersJson), cancellationToken);
        if (updated == 0)
        {
            return null;
        }

        var entity = await dbContext.PendingQuestions
            .AsNoTracking()
            .SingleAsync(x => x.QuestionId == questionId, cancellationToken);

        var notification = await dbContext.UserNotifications
            .SingleOrDefaultAsync(x => x.NotificationId == BuildQuestionNotificationId(questionId), cancellationToken);
        if (notification is not null)
        {
            notification.ReadAt ??= resolvedAt;
            notification.MetadataJson = BuildQuestionNotificationMetadata(entity);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return ToPendingQuestion(entity);
    }

    public async Task<PendingQuestionRecord?> MarkPendingQuestionSuspendedAsync(string questionId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.PendingQuestions
            .SingleOrDefaultAsync(x => x.QuestionId == questionId && x.State == (int)PendingQuestionState.Pending, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        entity.SuspendedAt ??= DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToPendingQuestion(entity);
    }

    private static string BuildQuestionNotificationId(string questionId) => $"user-question-{questionId}";

    private static string BuildQuestionNotificationMetadata(PendingQuestionEntity entity)
    {
        using var questionsDocument = JsonDocument.Parse(entity.QuestionsJson);
        var effectiveOwnerAgentId = entity.OwnerAgentId ?? entity.AgentId;
        return JsonSerializer.Serialize(new
        {
            chatSessionId = entity.ChatSessionId,
            questionId = entity.QuestionId,
            runId = entity.RunId,
            agentId = effectiveOwnerAgentId,
            askingAgentId = entity.AgentId,
            askingAgentDisplayName = entity.AskingAgentDisplayName,
            ownerAgentId = entity.OwnerAgentId,
            channel = ((ChannelKind)entity.Channel).ToString(),
            state = ((PendingQuestionState)entity.State).ToString(),
            questions = questionsDocument.RootElement.Clone()
        }, JsonOptions);
    }

    private static PendingQuestionRecord ToPendingQuestion(PendingQuestionEntity entity)
    {
        var questions = JsonSerializer.Deserialize<List<QuestionDescriptor>>(entity.QuestionsJson, JsonOptions) ?? [];
        var answers = entity.AnswersJson is null
            ? null
            : JsonSerializer.Deserialize<List<UserQuestionAnswer>>(entity.AnswersJson, JsonOptions);

        return new PendingQuestionRecord(
            entity.QuestionId,
            entity.RunId,
            entity.ToolCallId,
            entity.AgentId,
            entity.UserId,
            (ChannelKind)entity.Channel,
            questions,
            (PendingQuestionState)entity.State,
            entity.CreatedAt,
            entity.SuspendedAt,
            entity.ResolvedAt,
            answers,
            entity.CorrelationId,
            entity.WorkflowPlanId,
            entity.WorkflowNodeId,
            entity.JobId,
            entity.NotificationId,
            entity.OwnerAgentId,
            entity.AskingAgentDisplayName, entity.ChatSessionId);
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    public async Task<IReadOnlyList<AgentTask>> ListTasksAsync(string userId, string? agentId, AgentTaskStatus? status, CancellationToken cancellationToken)
    {
        var query = dbContext.Tasks
            .AsNoTracking()
            .Where(x => x.UserId == userId);

        if (!string.IsNullOrWhiteSpace(agentId))
        {
            query = query.Where(x => x.AgentId == agentId);
        }

        var rows = await query.ToListAsync(cancellationToken);

        rows = rows
            .OrderBy(x => x.Status)
            .ThenBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .ToList();

        var tasks = await ToTasksWithResolvedResultsAsync(rows, cancellationToken);
        return status is null
            ? tasks
            : tasks.Where(task => task.Status == status.Value).ToList();
    }

    public async Task<CursorPage<AgentTask>> ListTasksPageAsync(
        string userId,
        string? agentId,
        AgentTaskStatus? status,
        int limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var query = dbContext.Tasks.AsNoTracking().Where(x => x.UserId == userId);
        if (!string.IsNullOrWhiteSpace(agentId)) query = query.Where(x => x.AgentId == agentId);
        if (status is not null) query = query.Where(x => x.Status == (int)status.Value);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!OpaqueSessionCursor.TryDecode(cursor, out var decoded))
                throw new ArgumentException("The pagination cursor is invalid.", nameof(cursor));
            query = query.Where(x => x.CreatedAt < decoded.Timestamp || (x.CreatedAt == decoded.Timestamp && x.Id < decoded.Id));
        }

        var rows = await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var nextCursor = hasMore && rows.Count > 0 ? OpaqueSessionCursor.Encode(rows[^1].CreatedAt, rows[^1].Id) : null;
        return new CursorPage<AgentTask>(await ToTasksWithResolvedResultsAsync(rows, cancellationToken), nextCursor);
    }

    public async Task<AgentTask?> GetTaskAsync(string taskId, string userId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.Tasks
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.TaskId == taskId && x.UserId == userId, cancellationToken);

        if (entity is null)
        {
            return null;
        }

        var resolved = await ToTasksWithResolvedResultsAsync([entity], cancellationToken);
        return resolved[0];
    }

    public async Task<AgentTask> AddTaskAsync(AgentTaskCreate request, CancellationToken cancellationToken)
    {
        var entity = new TaskEntity
        {
            TaskId = Guid.NewGuid().ToString("N"),
            AgentId = request.AgentId,
            UserId = request.UserId,
            Title = request.Title.Trim(),
            Description = request.Description.Trim(),
            Status = (int)AgentTaskStatus.Backlog,
            CreatedAt = DateTimeOffset.UtcNow
        };

        dbContext.Tasks.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToTask(entity);
    }

    public async Task<AgentTask?> UpdateBacklogTaskAsync(string taskId, AgentTaskBacklogUpdate request, CancellationToken cancellationToken)
    {
        var entity = await dbContext.Tasks.SingleOrDefaultAsync(x => x.TaskId == taskId && x.UserId == request.UserId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        if (entity.Status != (int)AgentTaskStatus.Backlog)
        {
            throw new InvalidOperationException("Only backlog tasks can be edited.");
        }

        entity.AgentId = request.AgentId;
        entity.Title = request.Title.Trim();
        entity.Description = request.Description.Trim();

        await dbContext.SaveChangesAsync(cancellationToken);
        return ToTask(entity);
    }

    public async Task<AgentTask?> MarkTaskDispatchedAsync(string taskId, string userId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.Tasks.SingleOrDefaultAsync(x => x.TaskId == taskId && x.UserId == userId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        if (entity.Status != (int)AgentTaskStatus.Backlog)
        {
            throw new InvalidOperationException("Only backlog tasks can be moved to todos.");
        }

        entity.Status = (int)AgentTaskStatus.Todos;
        entity.FailureReason = null;
        entity.FinishedAt = null;
        entity.ResultSummary = null;
        entity.ConfiguredArtifactsJson = null;

        await dbContext.SaveChangesAsync(cancellationToken);
        await AddTaskNotificationAsync(entity, "info", "Task dispatched", $"{entity.Title} was queued for execution.", cancellationToken);
        return ToTask(entity);
    }

    public async Task<AgentTask?> RevertTaskDispatchAsync(string taskId, string userId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.Tasks.SingleOrDefaultAsync(x => x.TaskId == taskId && x.UserId == userId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        if (entity.Status == (int)AgentTaskStatus.Done || entity.Status == (int)AgentTaskStatus.Configured || entity.Status == (int)AgentTaskStatus.Failed)
        {
            return ToTask(entity);
        }

        entity.Status = (int)AgentTaskStatus.Backlog;
        entity.StartedAt = null;
        entity.FinishedAt = null;
        entity.RunId = null;
        entity.FailureReason = null;
        entity.ResultSummary = null;
        entity.ConfiguredArtifactsJson = null;

        await dbContext.SaveChangesAsync(cancellationToken);
        return ToTask(entity);
    }

    public async Task<bool> DeleteTaskAsync(string taskId, string userId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.Tasks.SingleOrDefaultAsync(x => x.TaskId == taskId && x.UserId == userId, cancellationToken);
        if (entity is null)
        {
            return false;
        }

        if (entity.Status != (int)AgentTaskStatus.Backlog
            && entity.Status != (int)AgentTaskStatus.Done
            && entity.Status != (int)AgentTaskStatus.Configured
            && entity.Status != (int)AgentTaskStatus.Failed)
        {
            throw new InvalidOperationException("Only backlog, configured, done, or failed tasks can be deleted.");
        }

        dbContext.Tasks.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<AgentTask?> MarkTaskFailedByCorrelationAsync(string correlationId, string failureReason, CancellationToken cancellationToken)
    {
        if (!AgentTaskCorrelation.TryParse(correlationId, out var taskId))
        {
            return null;
        }

        var entity = await dbContext.Tasks.SingleOrDefaultAsync(x => x.TaskId == taskId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        if (entity.Status == (int)AgentTaskStatus.Done || entity.Status == (int)AgentTaskStatus.Failed)
        {
            return ToTask(entity);
        }

        entity.Status = (int)AgentTaskStatus.Failed;
        entity.FinishedAt = DateTimeOffset.UtcNow;
        entity.FailureReason = string.IsNullOrWhiteSpace(failureReason) ? "Task processing failed." : failureReason;
        entity.ResultSummary = null;

        await dbContext.SaveChangesAsync(cancellationToken);
        await AddTaskNotificationAsync(entity, "error", "Task failed", entity.FailureReason, cancellationToken);
        return ToTask(entity);
    }

    public async Task<SessionMessage> AddMessageAsync(string agentId, SessionMessage message, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var chatSessionId = message.ChatSessionId ?? await ChatIdForRunAsync(message.RunId, message.UserId, cancellationToken, message.Channel);
        chatSessionId = await ResolveChatIdAsync(agentId, message.UserId, message.Channel, chatSessionId, true, cancellationToken, allowOriginAgent: true);
        var chat = await LockChatAsync(chatSessionId!, cancellationToken);
        message = message with { ChatSessionId = chatSessionId };
        var toPersist = string.IsNullOrWhiteSpace(message.MessageId)
            ? message with { MessageId = Guid.NewGuid().ToString("N"), Timestamp = DateTimeOffset.UtcNow }
            : message;

        var entity = new SessionMessageEntity
        {
            ChatSessionId = chatSessionId,
            MessageId = toPersist.MessageId,
            AgentId = agentId,
            UserId = toPersist.UserId,
            Content = toPersist.Content,
            AttachmentsJson = SerializeAttachments(toPersist.Attachments),
            RunId = toPersist.RunId,
            Role = (int)toPersist.Role,
            Kind = (int)toPersist.Kind,
            Channel = (int)toPersist.Channel,
            Timestamp = toPersist.Timestamp
        };

        dbContext.Messages.Add(entity);
        chat.LastActivityAt = DateTimeOffset.UtcNow;
        if (!chat.TitleIsManual && !chat.TitleGenerated && message.Role == SessionMessageRole.User
            && message.Kind == SessionMessageKind.User && !string.IsNullOrWhiteSpace(message.Content))
        {
            chat.Title = GenerateChatTitle(message.Content);
            chat.TitleGenerated = true;
        }
        await dbContext.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return toPersist;
    }

    public async Task<IReadOnlyList<SessionMessage>> GetMessagesAsync(string agentId, string? userId, ChannelKind? channel, int? limit, long? afterSequence, CancellationToken cancellationToken, string? chatSessionId = null)
    {
        chatSessionId = await ResolveChatIdAsync(agentId, userId, channel, chatSessionId, false, cancellationToken);
        var query = dbContext.Messages
            .AsNoTracking()
            .Where(x => x.AgentId == agentId);

        query = channel is null && chatSessionId is null
            ? query.Where(x => dbContext.ChatSessions.Any(chat => chat.ChatSessionId == x.ChatSessionId && chat.IsDefault))
            : query.Where(x => x.ChatSessionId == chatSessionId);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            query = query.Where(x => x.UserId == userId);
        }

        if (channel is not null)
        {
            query = query.Where(x => x.Channel == (int)channel.GetValueOrDefault());
        }

        if (afterSequence is > 0)
        {
            query = query.Where(x => x.Id > afterSequence.Value);
        }

        List<SessionMessageEntity> entities;
        if (afterSequence is > 0)
        {
            var orderedQuery = query.OrderBy(x => x.Id);

            if (limit is > 0)
            {
                entities = await orderedQuery.Take(limit.Value).ToListAsync(cancellationToken);
            }
            else
            {
                entities = await orderedQuery.ToListAsync(cancellationToken);
            }
        }
        else if (limit is > 0)
        {
            entities = await query
                .OrderByDescending(x => x.Id)
                .ThenByDescending(x => x.Id)
                .Take(limit.Value)
                .ToListAsync(cancellationToken);

            entities = entities
                .OrderBy(x => x.Timestamp)
                .ThenBy(x => x.Id)
                .ToList();
        }
        else
        {
            entities = await query
                .ToListAsync(cancellationToken);

            entities = entities
                .OrderBy(x => x.Timestamp)
                .ThenBy(x => x.Id)
                .ToList();
        }

        SessionHistoryMetricEntity? metric = null;
        if (!string.IsNullOrWhiteSpace(userId) && channel is not null)
        {
            metric = await dbContext.SessionHistoryMetrics
                .AsNoTracking()
                .SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel.GetValueOrDefault(), cancellationToken);
        }

        var rows = entities
            .Select(x => new SessionMessage(
                x.MessageId,
                x.UserId,
                x.Content,
                (ChannelKind)x.Channel,
                x.Timestamp,
                x.RunId,
                (SessionMessageRole)x.Role,
                (SessionMessageKind)x.Kind,
                DeserializeAttachments(x.AttachmentsJson),
                x.Id,
                metric?.InputTokens,
                metric?.WarningThreshold,
                metric?.WarnForChatHistorySize ?? false,
                metric?.ObservedAt,
                metric is null ? HistoryMetricProvenance.Observed : (HistoryMetricProvenance)metric.Provenance,
                x.ChatSessionId
            ))
            .ToList();

        return rows;
    }

    public async Task<CursorPage<SessionMessage>> GetMessagesPageAsync(
        string agentId,
        string? userId,
        ChannelKind? channel,
        int limit,
        string? cursor,
        CancellationToken cancellationToken, string? chatSessionId = null)
    {
        chatSessionId = await ResolveChatIdAsync(agentId, userId, channel, chatSessionId, false, cancellationToken);
        var query = dbContext.Messages.AsNoTracking().Where(x => x.AgentId == agentId);
        query = channel is null && chatSessionId is null
            ? query.Where(x => dbContext.ChatSessions.Any(chat => chat.ChatSessionId == x.ChatSessionId && chat.IsDefault))
            : query.Where(x => x.ChatSessionId == chatSessionId);
        if (!string.IsNullOrWhiteSpace(userId)) query = query.Where(x => x.UserId == userId);
        if (channel is not null) query = query.Where(x => x.Channel == (int)channel.GetValueOrDefault());
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!OpaqueSessionCursor.TryDecodeSequence(cursor, out var sequence, out _))
                throw new ArgumentException("The pagination cursor is invalid.", nameof(cursor));
            query = query.Where(x => x.Id < sequence);
        }

        var entities = await query.OrderByDescending(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = entities.Count > limit;
        if (hasMore) entities.RemoveAt(entities.Count - 1);
        var nextCursor = hasMore && entities.Count > 0
            ? OpaqueSessionCursor.EncodeSequence(entities[^1].Id, entities[^1].Id)
            : null;
        entities.Reverse();
        SessionHistoryMetricEntity? metric = null;
        if (!string.IsNullOrWhiteSpace(userId) && channel is not null)
        {
            metric = await dbContext.SessionHistoryMetrics.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel.GetValueOrDefault(), cancellationToken);
        }
        var items = entities.Select(x => new SessionMessage(
            x.MessageId,
            x.UserId,
            x.Content,
            (ChannelKind)x.Channel,
            x.Timestamp,
            x.RunId,
            (SessionMessageRole)x.Role,
            (SessionMessageKind)x.Kind,
            DeserializeAttachments(x.AttachmentsJson),
            x.Id,
            metric?.InputTokens,
            metric?.WarningThreshold,
            metric?.WarnForChatHistorySize ?? false,
            metric?.ObservedAt,
            metric is null ? HistoryMetricProvenance.Observed : (HistoryMetricProvenance)metric.Provenance,
                x.ChatSessionId)).ToArray();
        return new CursorPage<SessionMessage>(items, nextCursor);
    }

    public async Task<SessionHistoryMetricsUpdate> UpsertHistoryMetricsAsync(string agentId, SessionHistoryMetricsUpdate update, CancellationToken cancellationToken)
    {
        await using var chatTransaction = dbContext.Database.CurrentTransaction is null ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        var chatSessionId = await ResolveChatIdAsync(agentId, update.UserId, update.Channel, update.ChatSessionId ?? await ChatIdForRunAsync(update.RunId, update.UserId, cancellationToken, update.Channel), true, cancellationToken, allowOriginAgent: true);
        await LockChatAsync(chatSessionId!, cancellationToken);
        if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(update.UserId))
        {
            throw new ArgumentException("agentId and userId are required.");
        }

        var inputTokens = Math.Max(0, update.InputTokens);
        var threshold = Math.Max(1, update.WarningThreshold);
        var now = DateTimeOffset.UtcNow;
        var entity = await dbContext.SessionHistoryMetrics
            .SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == update.UserId && x.Channel == (int)update.Channel, cancellationToken)
            ?? new SessionHistoryMetricEntity
            {
                ChatSessionId = chatSessionId,
                AgentId = agentId,
                UserId = update.UserId,
                Channel = (int)update.Channel
            };

        entity.InputTokens = inputTokens;
        entity.WarningThreshold = threshold;
        entity.WarnForChatHistorySize = update.WarnForChatHistorySize;
        entity.ObservedAt = update.ObservedAt == default ? now : update.ObservedAt;
        entity.RunId = NormalizeNullable(update.RunId);
        entity.Provenance = (int)update.Provenance;

        if (dbContext.Entry(entity).State == EntityState.Detached)
        {
            dbContext.SessionHistoryMetrics.Add(entity);
        }

        if (entity.WarnForChatHistorySize && update.CreateWarningNotification)
        {
            entity.NotificationId ??= CreateChatHistoryNotificationId(entity.AgentId, entity.UserId + ":" + chatSessionId, entity.Channel);
            await EnsureChatHistoryWarningNotificationAsync(entity, update.AgentDisplayName, cancellationToken);
        }
        else if (!entity.WarnForChatHistorySize && !string.IsNullOrWhiteSpace(entity.NotificationId))
        {
            var notification = await dbContext.UserNotifications
                .SingleOrDefaultAsync(x => x.UserId == entity.UserId && x.NotificationId == entity.NotificationId, cancellationToken);
            if (notification is not null)
            {
                dbContext.UserNotifications.Remove(notification);
            }
            entity.NotificationId = null;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        if (chatTransaction is not null) await chatTransaction.CommitAsync(cancellationToken);
        return update with
        {
            InputTokens = entity.InputTokens,
            WarningThreshold = entity.WarningThreshold,
            WarnForChatHistorySize = entity.WarnForChatHistorySize,
            ObservedAt = entity.ObservedAt,
            RunId = entity.RunId
        };
    }

    public async Task<SessionClearResult> ClearMessagesAsync(string agentId, string userId, ChannelKind channel, CancellationToken cancellationToken, string? chatSessionId = null)
    {
        chatSessionId = await ResolveChatIdAsync(agentId, userId, channel, chatSessionId, false, cancellationToken);
        var entities = await dbContext.Messages
            .Where(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel)
            .ToListAsync(cancellationToken);

        var deletedMessageCount = entities.Count;
        if (deletedMessageCount > 0)
        {
            dbContext.Messages.RemoveRange(entities);
        }

        var metric = await dbContext.SessionHistoryMetrics
            .SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel, cancellationToken);
        if (metric is not null)
        {
            dbContext.SessionHistoryMetrics.Remove(metric);
            if (!string.IsNullOrWhiteSpace(metric.NotificationId))
            {
                var notification = await dbContext.UserNotifications
                    .SingleOrDefaultAsync(x => x.UserId == userId && x.NotificationId == metric.NotificationId, cancellationToken);
                if (notification is not null)
                {
                    dbContext.UserNotifications.Remove(notification);
                }
            }
        }

        var checkpoint = await dbContext.SessionContextCheckpoints
            .SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel, cancellationToken);
        if (checkpoint is not null)
        {
            dbContext.SessionContextCheckpoints.Remove(checkpoint);
        }

        var activeCompressionStatuses = new[]
        {
            (int)HistoryCompressionStatus.Queued,
            (int)HistoryCompressionStatus.Running
        };
        var activeCompressions = await dbContext.SessionHistoryCompressionOperations
            .Where(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel && activeCompressionStatuses.Contains(x.Status))
            .ToListAsync(cancellationToken);
        foreach (var operation in activeCompressions)
        {
            operation.Status = (int)HistoryCompressionStatus.Cancelled;
            operation.CompletedAt = DateTimeOffset.UtcNow;
            operation.ErrorCode = "history_cleared";
            operation.ErrorMessage = "Chat history was cleared while compression was active.";
            operation.LeaseExpiresAt = null;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return new SessionClearResult(agentId, userId, channel, deletedMessageCount, DateTimeOffset.UtcNow);
    }

    public async Task<HistoryCompressionOperation> BeginHistoryCompressionAsync(
        string agentId,
        HistoryCompressionStartRequest request,
        CancellationToken cancellationToken)
    {
        var chatSessionId = await ResolveChatIdAsync(agentId, request.UserId, request.Channel, request.ChatSessionId, true, cancellationToken);
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await LockChatAsync(chatSessionId!, cancellationToken);
        var activeStatuses = new[] { (int)HistoryCompressionStatus.Queued, (int)HistoryCompressionStatus.Running };
        var active = await dbContext.SessionHistoryCompressionOperations
            .Where(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == request.UserId && x.Channel == (int)request.Channel && activeStatuses.Contains(x.Status))
            .OrderByDescending(x => x.RequestedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (active is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return ToHistoryCompressionOperation(active);
        }

        var hasPendingQuestion = await dbContext.PendingQuestions.AsNoTracking().AnyAsync(
            x => x.ChatSessionId == chatSessionId
                && x.UserId == request.UserId
                && x.Channel == (int)request.Channel
                && x.State == (int)PendingQuestionState.Pending,
            cancellationToken);
        if (hasPendingQuestion)
        {
            throw new HistoryCompressionConflictException("chat_not_idle", "Wait for the current agent activity to finish before compressing chat history.");
        }

        var checkpoint = await dbContext.SessionContextCheckpoints.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == request.UserId && x.Channel == (int)request.Channel, cancellationToken);
        var afterSequence = checkpoint?.CompactedThroughSequence ?? 0;
        var messages = await dbContext.Messages.AsNoTracking()
            .Where(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == request.UserId && x.Channel == (int)request.Channel && x.Id > afterSequence)
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);

        if (messages.Count == 0 || messages[^1].Role == (int)SessionMessageRole.User)
        {
            throw new HistoryCompressionConflictException("chat_not_idle", "Wait for the assistant response before compressing chat history.");
        }

        var userTurnStarts = messages
            .Select((message, index) => (message, index))
            .Where(item => item.message.Role == (int)SessionMessageRole.User && item.message.Kind == (int)SessionMessageKind.User)
            .Select(item => item.index)
            .ToArray();
        if (userTurnStarts.Length <= 4)
        {
            throw new HistoryCompressionConflictException("nothing_to_compress", "There is not enough older chat history to compress yet.");
        }

        var retainedStartIndex = userTurnStarts[^4];
        var compactThroughSequence = messages[retainedStartIndex - 1].Id;
        var metric = await dbContext.SessionHistoryMetrics.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == request.UserId && x.Channel == (int)request.Channel, cancellationToken);
        var entity = new SessionHistoryCompressionOperationEntity
        {
            OperationId = request.OperationId,
            ChatSessionId = chatSessionId,
            AgentId = agentId,
            UserId = request.UserId,
            Channel = (int)request.Channel,
            Status = (int)HistoryCompressionStatus.Queued,
            SnapshotSequence = messages[^1].Id,
            CompactThroughSequence = compactThroughSequence,
            RetainedTurnCount = 4,
            RequestedAt = request.RequestedAt == default ? DateTimeOffset.UtcNow : request.RequestedAt,
            WarningThreshold = metric?.WarningThreshold
        };
        dbContext.SessionHistoryCompressionOperations.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToHistoryCompressionOperation(entity);
    }

    public async Task<HistoryCompressionOperation?> GetCurrentHistoryCompressionAsync(
        string agentId,
        string userId,
        ChannelKind channel,
        CancellationToken cancellationToken, string? chatSessionId = null)
    {
        chatSessionId = await ResolveChatIdAsync(agentId, userId, channel, chatSessionId, false, cancellationToken);
        var entity = await dbContext.SessionHistoryCompressionOperations
            .Where(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel)
            .OrderByDescending(x => x.RequestedAt)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (entity is not null
            && entity.Status is (int)HistoryCompressionStatus.Queued or (int)HistoryCompressionStatus.Running
            && ((entity.Status == (int)HistoryCompressionStatus.Queued && entity.RequestedAt < DateTimeOffset.UtcNow.AddMinutes(-15))
                || (entity.Status == (int)HistoryCompressionStatus.Running && entity.LeaseExpiresAt < DateTimeOffset.UtcNow)))
        {
            entity.Status = (int)HistoryCompressionStatus.Failed;
            entity.CompletedAt = DateTimeOffset.UtcNow;
            entity.ErrorCode = "compression_lease_expired";
            entity.ErrorMessage = "Compression stopped unexpectedly. Chat history was not changed.";
            entity.LeaseExpiresAt = null;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        return entity is null ? null : ToHistoryCompressionOperation(entity);
    }

    public async Task<bool> IsHistoryCompressionActiveAsync(
        string agentId,
        string userId,
        ChannelKind channel,
        CancellationToken cancellationToken, string? chatSessionId = null)
    {
        chatSessionId = await ResolveChatIdAsync(agentId, userId, channel, chatSessionId, false, cancellationToken);
        var activeStatuses = new[] { (int)HistoryCompressionStatus.Queued, (int)HistoryCompressionStatus.Running };
        return await dbContext.SessionHistoryCompressionOperations.AsNoTracking().AnyAsync(
            x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel && activeStatuses.Contains(x.Status),
            cancellationToken);
    }

    public async Task<HistoryCompressionSource?> GetHistoryCompressionSourceAsync(
        string operationId,
        CancellationToken cancellationToken)
    {
        var operation = await dbContext.SessionHistoryCompressionOperations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OperationId == operationId, cancellationToken);
        if (operation is null || operation.Status is (int)HistoryCompressionStatus.Cancelled or (int)HistoryCompressionStatus.Succeeded or (int)HistoryCompressionStatus.Failed)
        {
            return null;
        }

        var checkpoint = await dbContext.SessionContextCheckpoints.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ChatSessionId == operation.ChatSessionId && x.AgentId == operation.AgentId && x.UserId == operation.UserId && x.Channel == operation.Channel, cancellationToken);
        var afterSequence = checkpoint?.CompactedThroughSequence ?? 0;
        var entities = await dbContext.Messages.AsNoTracking()
            .Where(x => x.ChatSessionId == operation.ChatSessionId && x.AgentId == operation.AgentId
                && x.UserId == operation.UserId
                && x.Channel == operation.Channel
                && x.Id > afterSequence
                && x.Id <= operation.SnapshotSequence)
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);
        var source = entities.Where(x => x.Id <= operation.CompactThroughSequence).Select(ToSessionMessage).ToArray();
        var retained = entities.Where(x => x.Id > operation.CompactThroughSequence).Select(ToSessionMessage).ToArray();
        var metric = await dbContext.SessionHistoryMetrics.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ChatSessionId == operation.ChatSessionId && x.AgentId == operation.AgentId && x.UserId == operation.UserId && x.Channel == operation.Channel, cancellationToken);
        return new HistoryCompressionSource(
            ToHistoryCompressionOperation(operation),
            checkpoint?.Summary,
            checkpoint?.CompactedThroughSequence,
            source,
            retained,
            metric?.InputTokens,
            metric?.WarningThreshold);
    }

    public async Task<HistoryCompressionOperation?> MarkHistoryCompressionRunningAsync(
        string operationId,
        HistoryCompressionRunningUpdate update,
        CancellationToken cancellationToken)
    {
        var entity = await dbContext.SessionHistoryCompressionOperations
            .SingleOrDefaultAsync(x => x.OperationId == operationId, cancellationToken);
        if (entity is null || entity.Status is (int)HistoryCompressionStatus.Cancelled or (int)HistoryCompressionStatus.Succeeded or (int)HistoryCompressionStatus.Failed)
        {
            return null;
        }
        var wasQueued = entity.Status == (int)HistoryCompressionStatus.Queued;
        entity.Status = (int)HistoryCompressionStatus.Running;
        entity.StartedAt ??= update.StartedAt == default ? DateTimeOffset.UtcNow : update.StartedAt;
        entity.WorkerId = update.WorkerId;
        if (wasQueued)
        {
            entity.AttemptCount += 1;
        }
        entity.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToHistoryCompressionOperation(entity);
    }

    public async Task<HistoryCompressionOperation?> CompleteHistoryCompressionAsync(
        string operationId,
        HistoryCompressionCompleteRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var operation = await dbContext.SessionHistoryCompressionOperations
            .SingleOrDefaultAsync(x => x.OperationId == operationId, cancellationToken);
        if (operation is null || (operation.Status != (int)HistoryCompressionStatus.Queued && operation.Status != (int)HistoryCompressionStatus.Running))
        {
            return null;
        }

        var checkpoint = await dbContext.SessionContextCheckpoints
            .SingleOrDefaultAsync(x => x.ChatSessionId == operation.ChatSessionId && x.AgentId == operation.AgentId && x.UserId == operation.UserId && x.Channel == operation.Channel, cancellationToken)
            ?? new SessionContextCheckpointEntity
            {
                ChatSessionId = operation.ChatSessionId,
                AgentId = operation.AgentId,
                UserId = operation.UserId,
                Channel = operation.Channel,
                Summary = request.Summary,
                SourceOperationId = operationId
            };
        checkpoint.Summary = request.Summary.Trim();
        checkpoint.CompactedThroughSequence = operation.CompactThroughSequence;
        checkpoint.SourceOperationId = operationId;
        checkpoint.UpdatedAt = request.CompletedAt == default ? DateTimeOffset.UtcNow : request.CompletedAt;
        if (dbContext.Entry(checkpoint).State == EntityState.Detached)
        {
            dbContext.SessionContextCheckpoints.Add(checkpoint);
        }

        operation.Status = (int)HistoryCompressionStatus.Succeeded;
        operation.CompletedAt = checkpoint.UpdatedAt;
        operation.LeaseExpiresAt = null;
        operation.Provider = request.Provider;
        operation.Model = request.Model;
        operation.InputTokens = request.InputTokens;
        operation.OutputTokens = request.OutputTokens;
        operation.EstimatedInputTokens = request.EstimatedInputTokens;
        operation.SummarizedMessageCount = request.SummarizedMessageCount;
        operation.ErrorCode = null;
        operation.ErrorMessage = null;

        await dbContext.SaveChangesAsync(cancellationToken);
        if (request.EstimatedInputTokens is int estimated && operation.WarningThreshold is int threshold)
        {
            await UpsertHistoryMetricsAsync(operation.AgentId, new SessionHistoryMetricsUpdate(
                operation.UserId,
                (ChannelKind)operation.Channel,
                estimated,
                threshold,
                estimated >= threshold,
                checkpoint.UpdatedAt,
                Provenance: HistoryMetricProvenance.EstimatedAfterCompression,
                CreateWarningNotification: false, ChatSessionId: operation.ChatSessionId), cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return ToHistoryCompressionOperation(operation);
    }

    public async Task<HistoryCompressionOperation?> FailHistoryCompressionAsync(
        string operationId,
        HistoryCompressionFailureRequest request,
        CancellationToken cancellationToken)
    {
        var entity = await dbContext.SessionHistoryCompressionOperations
            .SingleOrDefaultAsync(x => x.OperationId == operationId, cancellationToken);
        if (entity is null || entity.Status is (int)HistoryCompressionStatus.Succeeded or (int)HistoryCompressionStatus.Cancelled)
        {
            return null;
        }
        entity.Status = (int)(request.Cancelled ? HistoryCompressionStatus.Cancelled : HistoryCompressionStatus.Failed);
        entity.CompletedAt = request.CompletedAt == default ? DateTimeOffset.UtcNow : request.CompletedAt;
        entity.LeaseExpiresAt = null;
        entity.ErrorCode = request.ErrorCode;
        entity.ErrorMessage = request.ErrorMessage.Length <= 1000 ? request.ErrorMessage : request.ErrorMessage[..1000];
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToHistoryCompressionOperation(entity);
    }

    public async Task<SessionModelContext> GetModelContextAsync(
        string agentId,
        string userId,
        ChannelKind channel,
        int limit,
        CancellationToken cancellationToken, string? chatSessionId = null)
    {
        chatSessionId = await ResolveChatIdAsync(agentId, userId, channel, chatSessionId, false, cancellationToken, allowOriginAgent: true);
        var checkpoint = await dbContext.SessionContextCheckpoints.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel, cancellationToken);
        var afterSequence = checkpoint?.CompactedThroughSequence ?? 0;
        var safeLimit = Math.Max(0, limit);
        var query = dbContext.Messages.AsNoTracking()
            .Where(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel && x.Id > afterSequence);
        List<SessionMessageEntity> entities;
        if (safeLimit == 0)
        {
            entities = [];
        }
        else
        {
            entities = await query.OrderByDescending(x => x.Id).Take(safeLimit).ToListAsync(cancellationToken);
        }
        entities.Reverse();
        return new SessionModelContext(checkpoint?.Summary, checkpoint?.CompactedThroughSequence, entities.Select(ToSessionMessage).ToArray());
    }

    public async Task<SessionRuntimeInfo?> GetLatestRuntimeInfoAsync(string agentId, string userId, ChannelKind channel, CancellationToken cancellationToken, string? chatSessionId = null)
    {
        chatSessionId = await ResolveChatIdAsync(agentId, userId, channel, chatSessionId, false, cancellationToken);
        var latestRunId = await dbContext.Messages
            .AsNoTracking()
            .Where(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel && x.RunId != null)
            .OrderByDescending(x => x.Id)
            .Select(x => x.RunId)
            .FirstOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(latestRunId))
        {
            return null;
        }

        var run = await dbContext.Runs
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.RunId == latestRunId && x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)channel, cancellationToken);
        if (run is null)
        {
            return null;
        }

        var modelResponseStep = await dbContext.RunSteps
            .AsNoTracking()
            .Where(x => x.RunId == latestRunId && x.StepType == (int)RunStepType.ModelResponse)
            .OrderByDescending(x => x.StepOrder)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (modelResponseStep is null)
        {
            return null;
        }

        string? provider = null;
        string? model = null;
        int? inputTokens = null;
        int? outputTokens = null;
        int? totalTokens = null;

        if (!string.IsNullOrWhiteSpace(modelResponseStep.Output))
        {
            try
            {
                using var document = JsonDocument.Parse(modelResponseStep.Output);
                var root = document.RootElement;
                provider = TryReadString(root, "provider");
                model = TryReadString(root, "model");
                inputTokens = TryReadInt(root, "inputTokens");
                outputTokens = TryReadInt(root, "outputTokens");
                totalTokens = TryReadInt(root, "totalTokens");
            }
            catch (JsonException)
            {
            }
        }

        return new SessionRuntimeInfo(
            AgentId: agentId,
            UserId: userId,
            Channel: channel,
            RunId: latestRunId,
            Provider: provider,
            Model: model,
            InputTokens: inputTokens,
            OutputTokens: outputTokens,
            TotalTokens: totalTokens,
            ObservedAt: modelResponseStep.CompletedAt ?? modelResponseStep.StartedAt);
    }

    public async Task<SessionRetentionCleanupResult> CleanupExpiredHistoryAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
        => await CleanupExpiredHistoryAsync(new SessionRetentionCutoffs(cutoff, cutoff, cutoff, cutoff, int.MaxValue), cancellationToken);

    public async Task<SessionRetentionCleanupResult> CleanupExpiredHistoryAsync(SessionRetentionCutoffs cutoffs, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var expiredRuns = await dbContext.Runs.AsNoTracking()
            .Where(run => TerminalRunStatuses.Contains(run.Status)
                && run.CompletedAt != null
                && run.CompletedAt < cutoffs.TerminalContent)
            .OrderBy(run => run.Id)
            .Take(cutoffs.BatchSize)
            .Select(run => new RunStatisticsEntity
            {
                RunId = run.RunId,
                AgentId = run.AgentId,
                UserId = run.UserId,
                Status = run.Status,
                CreatedAt = run.CreatedAt,
                StartedAt = run.StartedAt,
                CompletedAt = run.CompletedAt
            }).ToListAsync(cancellationToken);
        var expiredRunIds = expiredRuns.Select(run => run.RunId).ToArray();
        var archivedRuns = await dbContext.RunStatistics.Where(x => expiredRunIds.Contains(x.RunId))
            .ToDictionaryAsync(x => x.RunId, cancellationToken);
        foreach (var run in expiredRuns)
        {
            if (archivedRuns.TryGetValue(run.RunId, out var existing))
                dbContext.Entry(existing).CurrentValues.SetValues(run);
            else
                dbContext.RunStatistics.Add(run);
        }
        // Save through the context so account-erasure fences also protect these records.
        // A failed archive aborts the same transaction as the technical-data cleanup.
        await dbContext.SaveChangesAsync(cancellationToken);
        var auditIds = dbContext.AuditEvents.Where(x => x.Timestamp < cutoffs.Audit)
            .OrderBy(x => x.Id).Take(cutoffs.BatchSize).Select(x => x.Id);
        var deletedAuditEventCount = await dbContext.AuditEvents.Where(x => auditIds.Contains(x.Id))
            .ExecuteDeleteAsync(cancellationToken);

        // Expired terminal runs and their steps. Delete the steps first — the RunId link is a
        // logical string reference, not a cascading foreign key.
        var deletedRunStepCount = await dbContext.RunSteps
            .Where(step => expiredRunIds.Contains(step.RunId))
            .ExecuteDeleteAsync(cancellationToken);
        var deletedRunCount = await dbContext.Runs
            .Where(run => expiredRunIds.Contains(run.RunId))
            .ExecuteDeleteAsync(cancellationToken);

        var terminalTaskStatuses = new[] { (int)AgentTaskStatus.Done, (int)AgentTaskStatus.Failed };
        var expiredTasks = await dbContext.Tasks.AsNoTracking()
            .Where(task => terminalTaskStatuses.Contains(task.Status) && task.FinishedAt != null && task.FinishedAt < cutoffs.TerminalContent)
            .OrderBy(task => task.Id).Take(cutoffs.BatchSize)
            .Select(task => new TaskStatisticsEntity
            {
                TaskId = task.TaskId,
                AgentId = task.AgentId,
                UserId = task.UserId,
                Status = task.Status,
                CreatedAt = task.CreatedAt,
                StartedAt = task.StartedAt,
                FinishedAt = task.FinishedAt
            }).ToListAsync(cancellationToken);
        var taskIds = expiredTasks.Select(task => task.TaskId).ToArray();
        var archivedTasks = await dbContext.TaskStatistics.Where(x => taskIds.Contains(x.TaskId))
            .ToDictionaryAsync(x => x.TaskId, cancellationToken);
        foreach (var task in expiredTasks)
        {
            if (archivedTasks.TryGetValue(task.TaskId, out var existing))
                dbContext.Entry(existing).CurrentValues.SetValues(task);
            else
                dbContext.TaskStatistics.Add(task);
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        var deletedTaskCount = await dbContext.Tasks.Where(task => taskIds.Contains(task.TaskId)).ExecuteDeleteAsync(cancellationToken);

        // Resolved questions age out with the rest of the history; Pending ones
        // deliberately never expire — a waiting question outlives any retention window.
        var questionIds = dbContext.PendingQuestions
            .Where(question => question.State != (int)PendingQuestionState.Pending
                && question.ResolvedAt != null
                && question.ResolvedAt < cutoffs.ResolvedState)
            .OrderBy(question => question.Id).Take(cutoffs.BatchSize).Select(question => question.Id);
        var deletedResolvedStateCount = await dbContext.PendingQuestions
            .Where(question => questionIds.Contains(question.Id)).ExecuteDeleteAsync(cancellationToken);

        var notificationIds = dbContext.UserNotifications
            .Where(notification => notification.ReadAt != null && notification.ReadAt < cutoffs.ResolvedState)
            .OrderBy(notification => notification.Id).Take(cutoffs.BatchSize).Select(notification => notification.Id);
        deletedResolvedStateCount += await dbContext.UserNotifications
            .Where(notification => notificationIds.Contains(notification.Id)).ExecuteDeleteAsync(cancellationToken);

        var compressionIds = dbContext.SessionHistoryCompressionOperations
            .Where(operation => operation.Status != (int)HistoryCompressionStatus.Queued
                && operation.Status != (int)HistoryCompressionStatus.Running
                && operation.CompletedAt != null && operation.CompletedAt < cutoffs.ResolvedState)
            .OrderBy(operation => operation.Id).Take(cutoffs.BatchSize).Select(operation => operation.Id);
        deletedResolvedStateCount += await dbContext.SessionHistoryCompressionOperations
            .Where(operation => compressionIds.Contains(operation.Id)).ExecuteDeleteAsync(cancellationToken);

        var usageIds = dbContext.UsageRecords.Where(record => record.OccurredAt < cutoffs.Usage)
            .OrderBy(record => record.Id).Take(cutoffs.BatchSize).Select(record => record.Id);
        var deletedUsageCount = await dbContext.UsageRecords.Where(record => usageIds.Contains(record.Id))
            .ExecuteDeleteAsync(cancellationToken);

        var oldRunStatistics = dbContext.RunStatistics.Where(x => x.CreatedAt < cutoffs.Usage)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.RunId).Take(cutoffs.BatchSize).Select(x => x.RunId);
        await dbContext.RunStatistics.Where(x => oldRunStatistics.Contains(x.RunId)).ExecuteDeleteAsync(cancellationToken);
        var oldTaskStatistics = dbContext.TaskStatistics.Where(x => x.CreatedAt < cutoffs.Usage)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.TaskId).Take(cutoffs.BatchSize).Select(x => x.TaskId);
        await dbContext.TaskStatistics.Where(x => oldTaskStatistics.Contains(x.TaskId)).ExecuteDeleteAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return new SessionRetentionCleanupResult(
            cutoffs.TerminalContent,
            DateTimeOffset.UtcNow,
            0, // Chat messages are retained until explicitly deleted.
            deletedAuditEventCount,
            deletedRunCount,
            deletedRunStepCount,
            0,
            deletedUsageCount,
            deletedResolvedStateCount,
            deletedTaskCount);
    }

    public async Task<AttachmentReferencePage> GetAttachmentReferencesAsync(string? cursor, int? limit, IConfiguration config, CancellationToken cancellationToken)
    {
        var attachmentJson = await dbContext.Messages.AsNoTracking()
            .Where(message => message.AttachmentsJson != null)
            .Select(message => message.AttachmentsJson)
            .ToListAsync(cancellationToken);
        var root = AttachmentStorageLocator.ResolveRootPath(config);
        return AttachmentReferenceCodec.Page(
            attachmentJson.SelectMany(json => AttachmentReferenceCodec.ExtractStorageKeys(json, root)),
            cursor,
            limit);
    }

    private static string? SerializeAttachments(IReadOnlyList<MessageAttachment>? attachments)
    {
        return attachments is { Count: > 0 }
            ? JsonSerializer.Serialize(attachments, JsonOptions)
            : null;
    }

    private static IReadOnlyList<MessageAttachment>? DeserializeAttachments(string? attachmentsJson)
    {
        if (string.IsNullOrWhiteSpace(attachmentsJson))
        {
            return null;
        }

        try
        {
            var attachments = JsonSerializer.Deserialize<List<MessageAttachment>>(attachmentsJson, JsonOptions);
            return attachments is { Count: > 0 } ? attachments : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<AuditEvent> AddAuditEventAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(auditEvent.EventId))
        {
            var existing = await dbContext.AuditEvents.AsNoTracking()
                .SingleOrDefaultAsync(x => x.EventId == auditEvent.EventId, cancellationToken);
            if (existing is not null)
                return new AuditEvent(existing.EventId, existing.Service, existing.Scope, existing.Action,
                    existing.AgentId, existing.UserId, existing.Status, existing.Details, existing.Timestamp, auditEvent.RunId);
        }
        var sanitizedDetails = (auditEventDetailsSanitizer ?? DefaultAuditEventDetailsSanitizer).Sanitize(auditEvent);
        var entity = new AuditEventEntity
        {
            EventId = string.IsNullOrWhiteSpace(auditEvent.EventId) ? Guid.NewGuid().ToString("N") : auditEvent.EventId,
            Service = auditEvent.Service,
            Scope = auditEvent.Scope,
            Action = auditEvent.Action,
            AgentId = auditEvent.AgentId,
            UserId = auditEvent.UserId,
            Status = auditEvent.Status,
            Details = sanitizedDetails,
            Timestamp = auditEvent.Timestamp == default ? DateTimeOffset.UtcNow : auditEvent.Timestamp
        };

        dbContext.AuditEvents.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new AuditEvent(
            EventId: entity.EventId,
            Service: entity.Service,
            Scope: entity.Scope,
            Action: entity.Action,
            AgentId: entity.AgentId,
            UserId: entity.UserId,
            Status: entity.Status,
            Details: entity.Details,
            Timestamp: entity.Timestamp,
            RunId: auditEvent.RunId);
    }

    public async Task<Run> AddRunAsync(Run run, CancellationToken cancellationToken)
    {
        await using var chatTransaction = dbContext.Database.CurrentTransaction is null ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        var chatSessionId = await ResolveChatIdAsync(run.AgentId, run.UserId, run.Channel, run.ChatSessionId, true, cancellationToken, allowOriginAgent: true);
        await LockChatAsync(chatSessionId!, cancellationToken);
        var createdAt = run.CreatedAt == default ? DateTimeOffset.UtcNow : run.CreatedAt;
        var toPersist = string.IsNullOrWhiteSpace(run.RunId)
            ? run with { RunId = Guid.NewGuid().ToString("N"), CreatedAt = createdAt }
            : run with { CreatedAt = createdAt };

        var entity = new RunEntity
        {
            ChatSessionId = chatSessionId,
            RunId = toPersist.RunId,
            AgentId = toPersist.AgentId,
            UserId = toPersist.UserId,
            Channel = (int)toPersist.Channel,
            Status = (int)toPersist.Status,
            CreatedAt = toPersist.CreatedAt,
            StartedAt = toPersist.StartedAt,
            CompletedAt = toPersist.CompletedAt,
            FailureReason = toPersist.FailureReason,
            CorrelationId = toPersist.CorrelationId,
            JobId = toPersist.JobId
        };

        dbContext.Runs.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);

        await SyncTaskStartedFromRunAsync(entity, cancellationToken);

        if (chatTransaction is not null) await chatTransaction.CommitAsync(cancellationToken);
        return ToRun(entity);
    }

    public async Task<Run?> GetRunAsync(string runId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.Runs
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.RunId == runId, cancellationToken);

        if (entity is null)
        {
            return null;
        }

        var usage = await LoadRunUsageAsync([entity.RunId], cancellationToken);
        return ToRun(entity, usage.GetValueOrDefault(entity.RunId));
    }

    public async Task<Run?> GetRunByCorrelationIdAsync(string correlationId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.Runs
            .AsNoTracking()
            .Where(x => x.CorrelationId == correlationId)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (entity is null)
        {
            return null;
        }

        var usage = await LoadRunUsageAsync([entity.RunId], cancellationToken);
        return ToRun(entity, usage.GetValueOrDefault(entity.RunId));
    }

    public async Task<IReadOnlyList<JobRunSummary>> GetRecentRunsByJobAsync(string agentId, string jobId, int limit, CancellationToken cancellationToken)
    {
        var safeLimit = limit;
        var normalizedAgentId = agentId.Trim();
        var normalizedJobId = jobId.Trim();

        var runs = await dbContext.Runs
            .AsNoTracking()
            .Where(x => x.AgentId == normalizedAgentId && x.JobId == normalizedJobId)
            .ToListAsync(cancellationToken);

        runs = runs
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(safeLimit)
            .ToList();

        var runIds = runs.Select(x => x.RunId).ToArray();
        var summaries = await ResolveFinalResponsesAsync(runIds, cancellationToken);
        var usage = await LoadRunUsageAsync(runIds, cancellationToken);

        return runs
            .Select(entity => new JobRunSummary(
                entity.RunId,
                entity.AgentId,
                entity.UserId,
                (ChannelKind)entity.Channel,
                (RunStatus)entity.Status,
                entity.CreatedAt,
                entity.StartedAt,
                entity.CompletedAt,
                entity.FailureReason,
                entity.JobId,
                summaries.TryGetValue(entity.RunId, out var resultSummary) ? resultSummary : null,
                usage.GetValueOrDefault(entity.RunId)?.InputTokens,
                usage.GetValueOrDefault(entity.RunId)?.OutputTokens,
                usage.GetValueOrDefault(entity.RunId)?.EstimatedCost) { CurrencyCode = usage.GetValueOrDefault(entity.RunId)?.CurrencyCode ?? "USD" })
            .ToList();
    }

    public Task<CursorPage<JobRunSummary>> GetRecentRunsByJobPageAsync(
        string agentId, string jobId, int limit, string? cursor, CancellationToken cancellationToken) =>
        GetRecentRunsPageAsync(agentId, jobId, limit, cursor, cancellationToken);

    public async Task<IReadOnlyList<JobRunSummary>> GetRecentRunsByAgentAsync(string agentId, int limit, CancellationToken cancellationToken)
    {
        var safeLimit = limit;
        var normalizedAgentId = agentId.Trim();

        var runs = await dbContext.Runs
            .AsNoTracking()
            .Where(x => x.AgentId == normalizedAgentId)
            .ToListAsync(cancellationToken);

        runs = runs
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(safeLimit)
            .ToList();

        var runIds = runs.Select(x => x.RunId).ToArray();
        var summaries = await ResolveFinalResponsesAsync(runIds, cancellationToken);
        var usage = await LoadRunUsageAsync(runIds, cancellationToken);

        return runs
            .Select(entity => new JobRunSummary(
                entity.RunId,
                entity.AgentId,
                entity.UserId,
                (ChannelKind)entity.Channel,
                (RunStatus)entity.Status,
                entity.CreatedAt,
                entity.StartedAt,
                entity.CompletedAt,
                entity.FailureReason,
                entity.JobId,
                summaries.TryGetValue(entity.RunId, out var resultSummary) ? resultSummary : null,
                usage.GetValueOrDefault(entity.RunId)?.InputTokens,
                usage.GetValueOrDefault(entity.RunId)?.OutputTokens,
                usage.GetValueOrDefault(entity.RunId)?.EstimatedCost) { CurrencyCode = usage.GetValueOrDefault(entity.RunId)?.CurrencyCode ?? "USD" })
            .ToList();
    }

    public Task<CursorPage<JobRunSummary>> GetRecentRunsByAgentPageAsync(
        string agentId, int limit, string? cursor, CancellationToken cancellationToken) =>
        GetRecentRunsPageAsync(agentId, null, limit, cursor, cancellationToken);

    private async Task<CursorPage<JobRunSummary>> GetRecentRunsPageAsync(
        string agentId,
        string? jobId,
        int limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var normalizedAgentId = agentId.Trim();
        var query = dbContext.Runs.AsNoTracking().Where(x => x.AgentId == normalizedAgentId);
        if (!string.IsNullOrWhiteSpace(jobId))
        {
            var normalizedJobId = jobId.Trim();
            query = query.Where(x => x.JobId == normalizedJobId);
        }
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!OpaqueSessionCursor.TryDecode(cursor, out var decoded))
                throw new ArgumentException("The pagination cursor is invalid.", nameof(cursor));
            query = query.Where(x => x.CreatedAt < decoded.Timestamp || (x.CreatedAt == decoded.Timestamp && x.Id < decoded.Id));
        }

        var runs = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = runs.Count > limit;
        if (hasMore) runs.RemoveAt(runs.Count - 1);
        var nextCursor = hasMore && runs.Count > 0 ? OpaqueSessionCursor.Encode(runs[^1].CreatedAt, runs[^1].Id) : null;
        var runIds = runs.Select(x => x.RunId).ToArray();
        var summaries = await ResolveFinalResponsesAsync(runIds, cancellationToken);
        var usage = await LoadRunUsageAsync(runIds, cancellationToken);
        var items = runs.Select(entity => new JobRunSummary(
            entity.RunId, entity.AgentId, entity.UserId, (ChannelKind)entity.Channel, (RunStatus)entity.Status,
            entity.CreatedAt, entity.StartedAt, entity.CompletedAt, entity.FailureReason, entity.JobId,
            summaries.TryGetValue(entity.RunId, out var summary) ? summary : null,
            usage.GetValueOrDefault(entity.RunId)?.InputTokens,
            usage.GetValueOrDefault(entity.RunId)?.OutputTokens,
            usage.GetValueOrDefault(entity.RunId)?.EstimatedCost) { CurrencyCode = usage.GetValueOrDefault(entity.RunId)?.CurrencyCode ?? "USD" }).ToArray();
        return new CursorPage<JobRunSummary>(items, nextCursor);
    }

    public async Task<Run?> UpdateRunAsync(string runId, RunUpdate update, CancellationToken cancellationToken)
    {
        var entity = await dbContext.Runs.SingleOrDefaultAsync(x => x.RunId == runId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        entity.Status = (int)update.Status;
        entity.StartedAt = update.StartedAt ?? entity.StartedAt;
        entity.CompletedAt = update.CompletedAt ?? entity.CompletedAt;
        entity.FailureReason = update.FailureReason ?? entity.FailureReason;

        await dbContext.SaveChangesAsync(cancellationToken);
        await SyncTaskFinishedFromRunAsync(entity, cancellationToken);
        return ToRun(entity);
    }

    public async Task<RunStep> AddRunStepAsync(RunStep runStep, CancellationToken cancellationToken)
    {
        var startedAt = runStep.StartedAt == default ? DateTimeOffset.UtcNow : runStep.StartedAt;
        var toPersist = string.IsNullOrWhiteSpace(runStep.StepId)
            ? runStep with { StepId = Guid.NewGuid().ToString("N"), StartedAt = startedAt }
            : runStep with { StartedAt = startedAt };

        var entity = new RunStepEntity
        {
            StepId = toPersist.StepId,
            RunId = toPersist.RunId,
            StepOrder = toPersist.StepOrder,
            StepType = (int)toPersist.StepType,
            Status = string.IsNullOrWhiteSpace(toPersist.Status) ? "pending" : toPersist.Status,
            Name = toPersist.Name,
            Input = toPersist.Input,
            Output = toPersist.Output,
            StartedAt = toPersist.StartedAt,
            CompletedAt = toPersist.CompletedAt,
            Error = toPersist.Error,
            Provider = toPersist.Provider,
            Model = toPersist.Model
        };

        dbContext.RunSteps.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);

        return ToRunStep(entity);
    }

    public async Task<IReadOnlyList<RunStep>> GetRunStepsAsync(string runId, CancellationToken cancellationToken)
    {
        return await dbContext.RunSteps
            .AsNoTracking()
            .Where(x => x.RunId == runId)
            .OrderBy(x => x.StepOrder)
            .ThenBy(x => x.Id)
            .Select(x => ToRunStep(x))
            .ToListAsync(cancellationToken);
    }

    public async Task<CursorPage<RunStep>> GetRunStepsPageAsync(
        string runId, int limit, string? cursor, CancellationToken cancellationToken)
    {
        var query = dbContext.RunSteps.AsNoTracking().Where(x => x.RunId == runId);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!OpaqueSessionCursor.TryDecodeSequence(cursor, out var stepOrder, out var id))
                throw new ArgumentException("The pagination cursor is invalid.", nameof(cursor));
            query = query.Where(x => x.StepOrder > stepOrder || (x.StepOrder == stepOrder && x.Id > id));
        }
        var rows = await query.OrderBy(x => x.StepOrder).ThenBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var nextCursor = hasMore && rows.Count > 0
            ? OpaqueSessionCursor.EncodeSequence(rows[^1].StepOrder, rows[^1].Id)
            : null;
        return new CursorPage<RunStep>(rows.Select(ToRunStep).ToArray(), nextCursor);
    }

    private async Task SyncTaskStartedFromRunAsync(RunEntity entity, CancellationToken cancellationToken)
    {
        if (!AgentTaskCorrelation.TryParse(entity.CorrelationId, out var taskId))
        {
            return;
        }

        var task = await dbContext.Tasks.SingleOrDefaultAsync(x => x.TaskId == taskId, cancellationToken);
        if (task is null)
        {
            return;
        }

        task.Status = (int)AgentTaskStatus.InProgress;
        task.StartedAt = entity.StartedAt ?? entity.CreatedAt;
        task.FinishedAt = null;
        task.RunId = entity.RunId;
        task.FailureReason = null;
        task.ResultSummary = null;
        task.ConfiguredArtifactsJson = null;
        await dbContext.SaveChangesAsync(cancellationToken);
        await AddTaskNotificationAsync(task, "info", "Task started", $"{task.Title} is now in progress.", cancellationToken);
    }

    private async Task SyncTaskFinishedFromRunAsync(RunEntity entity, CancellationToken cancellationToken)
    {
        if (!AgentTaskCorrelation.TryParse(entity.CorrelationId, out var taskId))
        {
            return;
        }

        var task = await dbContext.Tasks.SingleOrDefaultAsync(x => x.TaskId == taskId, cancellationToken);
        if (task is null)
        {
            return;
        }

        task.RunId ??= entity.RunId;

        if (entity.Status == (int)RunStatus.WaitingForInput)
        {
            // The run suspended on a user_question. The task is not finished —
            // it waits for the user; the question's own notification already
            // alerts them, so no task notification is added here.
            task.Status = (int)AgentTaskStatus.WaitingForInput;
            task.FinishedAt = null;
            task.FailureReason = null;
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        if (entity.Status == (int)RunStatus.Completed)
        {
            var terminalStatus = await DetermineTerminalTaskStatusAsync(entity.RunId, cancellationToken);
            task.Status = (int)terminalStatus;
            task.FinishedAt = entity.CompletedAt ?? DateTimeOffset.UtcNow;
            task.FailureReason = null;
            task.ResultSummary = await GetFinalResponseAsync(entity.RunId, cancellationToken);
            task.ConfiguredArtifactsJson = terminalStatus == AgentTaskStatus.Configured
                ? SerializeConfiguredArtifacts(await ExtractConfiguredArtifactsAsync(entity, cancellationToken))
                : null;
            await dbContext.SaveChangesAsync(cancellationToken);
            await AddTaskNotificationAsync(
                task,
                "success",
                terminalStatus == AgentTaskStatus.Configured ? "Task configured" : "Task completed",
                $"{task.Title} finished successfully.",
                cancellationToken);
            return;
        }

        if (entity.Status == (int)RunStatus.Failed || entity.Status == (int)RunStatus.DeadLettered)
        {
            task.Status = (int)AgentTaskStatus.Failed;
            task.FinishedAt = entity.CompletedAt ?? DateTimeOffset.UtcNow;
            task.FailureReason = entity.FailureReason;
            task.ResultSummary = null;
            task.ConfiguredArtifactsJson = null;
            await dbContext.SaveChangesAsync(cancellationToken);
            await AddTaskNotificationAsync(task, "error", "Task failed", task.FailureReason ?? "Task processing failed.", cancellationToken);
        }
    }

    private async Task AddTaskNotificationAsync(TaskEntity task, string severity, string title, string message, CancellationToken cancellationToken)
    {
        await AddNotificationAsync(new UserNotificationCreate(
            UserId: task.UserId,
            Source: "tasks",
            Severity: severity,
            Title: title,
            Message: message,
            AgentId: task.AgentId,
            TaskId: task.TaskId,
            RunId: task.RunId), cancellationToken);
    }

    private async Task<string?> GetFinalResponseAsync(string runId, CancellationToken cancellationToken)
    {
        var responses = await ResolveFinalResponsesAsync([runId], cancellationToken);
        var finalResponse = responses.TryGetValue(runId, out var resolved) ? resolved : null;

        return string.IsNullOrWhiteSpace(finalResponse)
            ? null
            : finalResponse.Trim();
    }

    private async Task<Dictionary<string, string?>> ResolveFinalResponsesAsync(IReadOnlyList<string> runIds, CancellationToken cancellationToken)
    {
        if (runIds.Count == 0)
        {
            return [];
        }

        var runSteps = await dbContext.RunSteps
            .AsNoTracking()
            .Where(x => runIds.Contains(x.RunId) && x.StepType == (int)RunStepType.FinalResponseStored && !string.IsNullOrWhiteSpace(x.Output))
            .OrderByDescending(x => x.StepOrder)
            .ThenByDescending(x => x.Id)
            .Select(x => new { x.RunId, x.Output })
            .ToListAsync(cancellationToken);

        return runSteps
            .GroupBy(x => x.RunId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.Output?.Trim()).FirstOrDefault(output => !string.IsNullOrWhiteSpace(output)),
                StringComparer.Ordinal);
    }

    private async Task<ConfiguredTaskArtifacts?> ExtractConfiguredArtifactsAsync(RunEntity run, CancellationToken cancellationToken)
    {
        var steps = await dbContext.RunSteps
            .AsNoTracking()
            .Where(x => x.RunId == run.RunId && x.StepType == (int)RunStepType.ToolCallCompleted && !string.IsNullOrWhiteSpace(x.Name))
            .OrderBy(x => x.StepOrder)
            .ThenBy(x => x.Id)
            .Select(x => new { x.Name, x.Input, x.Output })
            .ToListAsync(cancellationToken);

        var skills = new Dictionary<string, ConfiguredTaskSkillArtifact>(StringComparer.OrdinalIgnoreCase);
        var jobs = new Dictionary<string, ConfiguredTaskJobArtifact>(StringComparer.OrdinalIgnoreCase);

        foreach (var step in steps)
        {
            switch (step.Name)
            {
                case "settings_write":
                    AddSkillArtifact(skills, ParseSettingsWriteSkillArtifact(run.AgentId, step.Input, step.Output));
                    AddJobArtifacts(jobs, ParseSettingsWriteJobArtifacts(run.AgentId, step.Input));
                    break;
            }
        }

        if (skills.Count == 0 && jobs.Count == 0)
        {
            return null;
        }

        return new ConfiguredTaskArtifacts(skills.Values.ToArray(), jobs.Values.ToArray());
    }

    private async Task<AgentTaskStatus> DetermineTerminalTaskStatusAsync(string runId, CancellationToken cancellationToken)
    {
        var completedToolNames = await dbContext.RunSteps
            .AsNoTracking()
            .Where(x => x.RunId == runId && x.StepType == (int)RunStepType.ToolCallCompleted && !string.IsNullOrWhiteSpace(x.Name))
            .Select(x => x.Name!)
            .ToListAsync(cancellationToken);

        if (completedToolNames.Count > 0 && completedToolNames.All(name => ConfigurationOnlyToolNames.Contains(name)))
        {
            return AgentTaskStatus.Configured;
        }

        return AgentTaskStatus.Done;
    }

    private async Task<IReadOnlyList<AgentTask>> ToTasksWithResolvedResultsAsync(IReadOnlyList<TaskEntity> entities, CancellationToken cancellationToken)
    {
        var runIdsNeedingResult = entities
            .Where(x => (x.Status == (int)AgentTaskStatus.Done || x.Status == (int)AgentTaskStatus.Configured) && string.IsNullOrWhiteSpace(x.ResultSummary) && !string.IsNullOrWhiteSpace(x.RunId))
            .Select(x => x.RunId!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Dictionary<string, string?> resolvedResults;
        if (runIdsNeedingResult.Length == 0)
        {
            resolvedResults = [];
        }
        else
        {
            resolvedResults = await ResolveFinalResponsesAsync(runIdsNeedingResult, cancellationToken);
        }

        var runIdsNeedingClassification = entities
            .Where(x => (x.Status == (int)AgentTaskStatus.Done || x.Status == (int)AgentTaskStatus.Configured) && !string.IsNullOrWhiteSpace(x.RunId))
            .Select(x => x.RunId!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Dictionary<string, AgentTaskStatus> resolvedStatuses;
        if (runIdsNeedingClassification.Length == 0)
        {
            resolvedStatuses = [];
        }
        else
        {
            var toolSteps = await dbContext.RunSteps
                .AsNoTracking()
                .Where(x => runIdsNeedingClassification.Contains(x.RunId) && x.StepType == (int)RunStepType.ToolCallCompleted)
                .Select(x => new { x.RunId, x.Name })
                .ToListAsync(cancellationToken);

            resolvedStatuses = runIdsNeedingClassification.ToDictionary(
                runId => runId,
                runId =>
                {
                    var names = toolSteps
                        .Where(step => string.Equals(step.RunId, runId, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(step.Name))
                        .Select(step => step.Name!)
                        .ToList();

                    return names.Count > 0 && names.All(name => ConfigurationOnlyToolNames.Contains(name))
                        ? AgentTaskStatus.Configured
                        : AgentTaskStatus.Done;
                },
                StringComparer.Ordinal);
        }

        return entities
            .Select(entity =>
            {
                var resultSummary = entity.ResultSummary;
                if (string.IsNullOrWhiteSpace(resultSummary)
                    && (entity.Status == (int)AgentTaskStatus.Done || entity.Status == (int)AgentTaskStatus.Configured)
                    && !string.IsNullOrWhiteSpace(entity.RunId)
                    && resolvedResults.TryGetValue(entity.RunId, out var resolved)
                    && !string.IsNullOrWhiteSpace(resolved))
                {
                    resultSummary = resolved;
                }

                var statusOverride = (AgentTaskStatus)entity.Status;
                if ((statusOverride == AgentTaskStatus.Done || statusOverride == AgentTaskStatus.Configured)
                    && !string.IsNullOrWhiteSpace(entity.RunId)
                    && resolvedStatuses.TryGetValue(entity.RunId, out var resolvedStatus))
                {
                    statusOverride = resolvedStatus;
                }

                return ToTask(entity, resultSummary, statusOverride);
            })
            .ToList();
    }

    private async Task<Dictionary<string, RunUsageAggregate>> LoadRunUsageAsync(IReadOnlyCollection<string> runIds, CancellationToken cancellationToken)
    {
        if (runIds.Count == 0)
        {
            return [];
        }

        var distinctRunIds = runIds
            .Where(runId => !string.IsNullOrWhiteSpace(runId))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (distinctRunIds.Length == 0)
        {
            return [];
        }

        var usageRows = await dbContext.UsageRecords
            .AsNoTracking()
            .Where(x => distinctRunIds.Contains(x.RunId))
            .ToListAsync(cancellationToken);

        return usageRows
            .GroupBy(x => x.RunId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => new RunUsageAggregate(
                    InputTokens: group.All(x => x.InputTokens.HasValue) ? group.Sum(x => (long)x.InputTokens!.Value) : null,
                    OutputTokens: group.All(x => x.OutputTokens.HasValue) ? group.Sum(x => (long)x.OutputTokens!.Value) : null,
                    EstimatedCost: group.All(x => x.EstimatedCost.HasValue)
                        ? decimal.Round(group.Sum(x => x.EstimatedCost!.Value), 6, MidpointRounding.AwayFromZero)
                        : null,
                    CurrencyCode: group.Select(x => x.CurrencyCode).Distinct().Single()),
                StringComparer.Ordinal);
    }

    private static UserNotificationRecord ToNotificationContract(UserNotificationEntity entity)
    {
        return new UserNotificationRecord(
            entity.NotificationId,
            entity.UserId,
            entity.Source,
            entity.Severity,
            entity.Title,
            entity.Message,
            entity.CreatedAt,
            entity.ReadAt,
            entity.AgentId,
            entity.TaskId,
            entity.JobId,
            entity.RunId,
            entity.PlanId,
            entity.TemplateId,
            entity.MetadataJson);
    }

    private static string? NormalizeNullable(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static Run ToRun(RunEntity entity, RunUsageAggregate? usage = null)
    {
        return new Run(
            entity.RunId,
            entity.AgentId,
            entity.UserId,
            (ChannelKind)entity.Channel,
            (RunStatus)entity.Status,
            entity.CreatedAt,
            entity.StartedAt,
            entity.CompletedAt,
            entity.FailureReason,
            entity.CorrelationId,
            entity.JobId,
            usage?.InputTokens,
            usage?.OutputTokens,
            usage?.EstimatedCost, entity.ChatSessionId) { CurrencyCode = usage?.CurrencyCode ?? "USD" };
    }

    private static RunStep ToRunStep(RunStepEntity entity)
    {
        return new RunStep(
            entity.StepId,
            entity.RunId,
            entity.StepOrder,
            (RunStepType)entity.StepType,
            entity.Status,
            entity.Name,
            entity.Input,
            entity.Output,
            entity.StartedAt,
            entity.CompletedAt,
            entity.Error,
            entity.Provider,
            entity.Model);
    }

    private static SessionMessage ToSessionMessage(SessionMessageEntity entity)
    {
        return new SessionMessage(
            entity.MessageId,
            entity.UserId,
            entity.Content,
            (ChannelKind)entity.Channel,
            entity.Timestamp,
            entity.RunId,
            (SessionMessageRole)entity.Role,
            (SessionMessageKind)entity.Kind,
            DeserializeAttachments(entity.AttachmentsJson),
            entity.Id, ChatSessionId: entity.ChatSessionId);
    }

    private static HistoryCompressionOperation ToHistoryCompressionOperation(SessionHistoryCompressionOperationEntity entity)
    {
        return new HistoryCompressionOperation(
            entity.OperationId,
            entity.AgentId,
            entity.UserId,
            (ChannelKind)entity.Channel,
            (HistoryCompressionStatus)entity.Status,
            entity.SnapshotSequence,
            entity.CompactThroughSequence,
            entity.RetainedTurnCount,
            entity.RequestedAt,
            entity.StartedAt,
            entity.CompletedAt,
            entity.SummarizedMessageCount,
            entity.Provider,
            entity.Model,
            entity.InputTokens,
            entity.OutputTokens,
            entity.EstimatedInputTokens,
            entity.WarningThreshold,
            entity.ErrorCode,
            entity.ErrorMessage, entity.ChatSessionId);
    }

    private sealed record RunUsageAggregate(long? InputTokens, long? OutputTokens, decimal? EstimatedCost, string CurrencyCode);

    private static AgentTask ToTask(TaskEntity entity, string? resultSummaryOverride = null, AgentTaskStatus? statusOverride = null)
    {
        return new AgentTask(
            entity.TaskId,
            entity.AgentId,
            entity.UserId,
            entity.Title,
            entity.Description,
            statusOverride ?? (AgentTaskStatus)entity.Status,
            entity.CreatedAt,
            entity.StartedAt,
            entity.FinishedAt,
            entity.RunId,
            resultSummaryOverride ?? entity.ResultSummary,
            entity.FailureReason,
            DeserializeConfiguredArtifacts(entity.ConfiguredArtifactsJson));
    }

    private static void AddSkillArtifact(IDictionary<string, ConfiguredTaskSkillArtifact> skills, ConfiguredTaskSkillArtifact? artifact)
    {
        if (artifact is null)
        {
            return;
        }

        skills[$"{artifact.AgentId}:{artifact.Name}"] = artifact;
    }

    private static void AddJobArtifacts(IDictionary<string, ConfiguredTaskJobArtifact> jobs, IEnumerable<ConfiguredTaskJobArtifact> artifacts)
    {
        foreach (var artifact in artifacts)
        {
            jobs[$"{artifact.AgentId}:{artifact.JobId}"] = artifact;
        }
    }

    private static ConfiguredTaskSkillArtifact? ParseSettingsWriteSkillArtifact(string sourceAgentId, string? input, string? output)
    {
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        try
        {
            using var inputDocument = JsonDocument.Parse(input);
            var inputRoot = inputDocument.RootElement;
            var resourceType = TryReadString(inputRoot, "resourceType");
            if (!string.Equals(resourceType, "skill", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var targetAgentId = TryReadString(inputRoot, "agentId") ?? sourceAgentId;
            using var outputDocument = JsonDocument.Parse(output);
            var outputRoot = outputDocument.RootElement;
            if (!outputRoot.TryGetProperty("skill", out var skillElement))
            {
                return null;
            }

            var skillAgentId = TryReadString(outputRoot, "agentId")
                ?? TryReadString(skillElement, "agentId")
                ?? targetAgentId;
            var name = TryReadString(skillElement, "name");
            if (string.IsNullOrWhiteSpace(skillAgentId) || string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            return new ConfiguredTaskSkillArtifact(
                skillAgentId,
                name,
                TryReadString(skillElement, "shortName"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<ConfiguredTaskJobArtifact> ParseSettingsWriteJobArtifacts(string sourceAgentId, string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(input);
            var root = document.RootElement;
            var resourceType = TryReadString(root, "resourceType");
            if (!string.Equals(resourceType, "job", StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }

            var targetAgentId = TryReadString(root, "agentId") ?? sourceAgentId;
            return ParseJobArtifacts(targetAgentId, input);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IEnumerable<ConfiguredTaskJobArtifact> ParseJobArtifacts(string agentId, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("jobs", out var jobsElement) || jobsElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var artifacts = new List<ConfiguredTaskJobArtifact>();
            foreach (var jobElement in jobsElement.EnumerateArray())
            {
                var jobId = TryReadString(jobElement, "jobId");
                var name = TryReadString(jobElement, "name");
                if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                artifacts.Add(new ConfiguredTaskJobArtifact(agentId, jobId, name));
            }

            return artifacts;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? SerializeConfiguredArtifacts(ConfiguredTaskArtifacts? artifacts)
    {
        if (artifacts is null || (artifacts.Skills.Count == 0 && artifacts.Jobs.Count == 0))
        {
            return null;
        }

        return JsonSerializer.Serialize(artifacts, JsonOptions);
    }

    private static ConfiguredTaskArtifacts? DeserializeConfiguredArtifacts(string? configuredArtifactsJson)
    {
        if (string.IsNullOrWhiteSpace(configuredArtifactsJson))
        {
            return null;
        }

        try
        {
            var artifacts = JsonSerializer.Deserialize<ConfiguredTaskArtifacts>(configuredArtifactsJson, JsonOptions);
            return artifacts is null || (artifacts.Skills.Count == 0 && artifacts.Jobs.Count == 0)
                ? null
                : artifacts;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryReadString(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int? TryReadInt(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out var value)
            && value.TryGetInt32(out var parsed)
            ? parsed
            : null;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
