using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Session.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Session.Services;

public sealed partial class SessionStore
{
    public static string GenerateChatTitle(string content)
    {
        var text = Regex.Replace(content, @"\s+", " ").Trim();
        return string.Concat(text.EnumerateRunes().Take(60).Select(rune => rune.ToString()));
    }

    private Task<string?> ChatIdForRunAsync(string? runId, string userId, CancellationToken ct, ChannelKind? channel = null) =>
        dbContext.Runs.Where(x => x.RunId == runId && x.UserId == userId && (channel == null || x.Channel == (int)channel))
            .Select(x => x.ChatSessionId).FirstOrDefaultAsync(ct);

    public async Task<string?> ResolveChatIdAsync(string agentId, string? userId, ChannelKind? channel,
        string? chatSessionId, bool create, CancellationToken ct, bool allowOriginAgent = false)
    {
        chatSessionId = string.IsNullOrWhiteSpace(chatSessionId) ? null : chatSessionId;
        if (chatSessionId is not null)
        {
            var found = await dbContext.ChatSessions.AnyAsync(x => x.ChatSessionId == chatSessionId
                && x.UserId == userId && (allowOriginAgent || x.AgentId == agentId)
                && (channel == null || x.Channel == (int)channel), ct);
            if (!found) throw new BadHttpRequestException("Chat session not found.", 404);
            return chatSessionId;
        }
        if (string.IsNullOrWhiteSpace(userId) || channel is null) return null;
        var existing = await dbContext.ChatSessions.Where(x => x.AgentId == agentId && x.UserId == userId
            && x.Channel == (int)channel && x.IsDefault).Select(x => x.ChatSessionId).SingleOrDefaultAsync(ct);
        if (existing is not null || !create) return existing;
        // Serialize legacy default creation across service instances. Recheck after the lock.
        await using var transaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(ct) : null;
        var key = $"chat-default:{agentId}:{userId}:{channel}";
        await dbContext.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
        existing = await dbContext.ChatSessions.Where(x => x.AgentId == agentId && x.UserId == userId
            && x.Channel == (int)channel && x.IsDefault).Select(x => x.ChatSessionId).SingleOrDefaultAsync(ct);
        if (existing is null)
        {
            if (channel == ChannelKind.App) await LockChatNavigationAsync(agentId, userId, ct);
            var entity = NewChat(agentId, userId, channel.Value, true);
            if (channel == ChannelKind.App) await NavigationMembershipChangedAsync(agentId, userId, null, entity, ct);
            dbContext.ChatSessions.Add(entity);
            await dbContext.SaveChangesAsync(ct);
            existing = entity.ChatSessionId;
        }
        if (transaction is not null) await transaction.CommitAsync(ct);
        return existing;
    }

    private async Task<ChatSessionEntity> LockChatAsync(string id, CancellationToken ct) =>
        await dbContext.ChatSessions.FromSqlInterpolated($"SELECT * FROM \"ChatSessions\" WHERE \"ChatSessionId\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new BadHttpRequestException("Chat session not found.", 404);

    private static ChatSessionEntity NewChat(string agentId, string userId, ChannelKind channel, bool isDefault = false) => new()
    {
        ChatSessionId = Guid.NewGuid().ToString("N"), AgentId = agentId, UserId = userId, Channel = (int)channel,
        Title = "New chat", IsDefault = isDefault, CreatedAt = DateTimeOffset.UtcNow, LastActivityAt = DateTimeOffset.UtcNow
    };

    public async Task<ChatSessionRecord> CreateChatAsync(string agentId, string userId, CancellationToken ct)
    {
        await using var tx = await dbContext.Database.BeginTransactionAsync(ct);
        await LockChatNavigationAsync(agentId, userId, ct);
        var chat = NewChat(agentId, userId, ChannelKind.App);
        await NavigationMembershipChangedAsync(agentId, userId, null, chat, ct);
        dbContext.ChatSessions.Add(chat);
        await dbContext.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToChat(chat);
    }

    public async Task<CursorPage<ChatSessionRecord>> ListChatsAsync(string agentId, string userId, int limit, string? cursor, CancellationToken ct)
    {
        var query = dbContext.ChatSessions.AsNoTracking().Where(x => x.AgentId == agentId && x.UserId == userId && x.Channel == (int)ChannelKind.App);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!OpaqueSessionCursor.TryDecode(cursor, out var decoded)) throw new BadHttpRequestException("Invalid pagination cursor.");
            query = query.Where(x => x.LastActivityAt < decoded.Timestamp || (x.LastActivityAt == decoded.Timestamp && x.Id < decoded.Id));
        }
        var rows = await query.OrderByDescending(x => x.LastActivityAt).ThenByDescending(x => x.Id).Take(limit + 1).ToListAsync(ct);
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(rows.Count - 1);
        return new(await ChatRecordsWithStatusAsync(rows, ct), more ? OpaqueSessionCursor.Encode(rows[^1].LastActivityAt, rows[^1].Id) : null);
    }

    private async Task<ChatSessionRecord[]> ChatRecordsWithStatusAsync(IReadOnlyList<ChatSessionEntity> rows, CancellationToken ct)
    {
        var ids = rows.Select(x => x.ChatSessionId).ToArray();
        var busy = await dbContext.Runs.Where(x => ids.Contains(x.ChatSessionId!) && !TerminalRunStatuses.Contains(x.Status)).Select(x => x.ChatSessionId).Distinct().ToListAsync(ct);
        var questions = await dbContext.PendingQuestions.Where(x => ids.Contains(x.ChatSessionId!) && x.State == (int)PendingQuestionState.Pending).Select(x => x.ChatSessionId).Distinct().ToListAsync(ct);
        var compressions = await dbContext.SessionHistoryCompressionOperations.Where(x => ids.Contains(x.ChatSessionId!) && (x.Status == 0 || x.Status == 1)).Select(x => x.ChatSessionId).Distinct().ToListAsync(ct);
        return rows.Select(x => ToChat(x) with { IsWorking = busy.Contains(x.ChatSessionId) || compressions.Contains(x.ChatSessionId), HasPendingQuestion = questions.Contains(x.ChatSessionId) }).ToArray();
    }

    public async Task<ChatActivityStatus?> GetChatActivityAsync(string agentId, string userId, string chatSessionId, CancellationToken ct)
    {
        var ownsChat = await dbContext.ChatSessions.AsNoTracking().AnyAsync(x => x.ChatSessionId == chatSessionId
            && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)ChannelKind.App, ct);
        if (!ownsChat) return null;

        var run = await dbContext.Runs.AsNoTracking()
            .Where(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId && x.UserId == userId
                && x.Channel == (int)ChannelKind.App)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Select(x => new { x.RunId, x.Status, x.CreatedAt })
            .FirstOrDefaultAsync(ct);
        if (run is null) return new ChatActivityStatus("idle");
        if (run.Status == (int)RunStatus.WaitingForInput)
            return new ChatActivityStatus("waiting", run.RunId, RunCreatedAt: run.CreatedAt);
        if (TerminalRunStatuses.Contains(run.Status))
            return new ChatActivityStatus("idle", run.RunId, RunCreatedAt: run.CreatedAt);

        var latest = await dbContext.RunSteps.AsNoTracking()
            .Where(x => x.RunId == run.RunId && (x.StepType == (int)RunStepType.ToolCallRequested
                || x.StepType == (int)RunStepType.ToolCallStarted
                || x.StepType == (int)RunStepType.ToolCallCompleted
                || x.StepType == (int)RunStepType.ToolCallFailed
                || x.StepType == (int)RunStepType.ModelRequest
                || x.StepType == (int)RunStepType.FinalResponseStored))
            .OrderByDescending(x => x.StepOrder).ThenByDescending(x => x.Id)
            .Select(x => new { x.StepType, x.Name })
            .FirstOrDefaultAsync(ct);
        var toolRunning = latest is not null
            && (latest.StepType == (int)RunStepType.ToolCallRequested || latest.StepType == (int)RunStepType.ToolCallStarted)
            && !string.IsNullOrWhiteSpace(latest.Name);
        return toolRunning
            ? new ChatActivityStatus("tool", run.RunId, latest!.Name, run.CreatedAt)
            : new ChatActivityStatus("thinking", run.RunId, RunCreatedAt: run.CreatedAt);
    }

    public async Task<ChatSessionRecord> RenameChatAsync(string agentId, string userId, string id, string title, CancellationToken ct)
    {
        title = title?.Trim() ?? "";
        if (title.Length is < 1 or > 120) throw new BadHttpRequestException("The title must contain 1–120 characters.");
        await using var tx = await dbContext.Database.BeginTransactionAsync(ct);
        var chat = await LockChatAsync(id, ct);
        if (chat.AgentId != agentId || chat.UserId != userId || chat.Channel != (int)ChannelKind.App) throw new BadHttpRequestException("Chat session not found.", 404);
        chat.Title = title;
        chat.TitleIsManual = true;
        await dbContext.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToChat(chat);
    }

    // Connect holds the durable Route admission gate before invoking this operation.
    public async Task DeleteChatAsync(string agentId, string userId, string id, CancellationToken ct)
    {
        await using var tx = await dbContext.Database.BeginTransactionAsync(ct);
        await LockChatNavigationAsync(agentId, userId, ct);
        var chat = await LockChatAsync(id, ct);
        if (chat.AgentId != agentId || chat.UserId != userId || chat.Channel != (int)ChannelKind.App) throw new BadHttpRequestException("Chat session not found.", 404);
        if (await dbContext.Runs.AnyAsync(x => x.ChatSessionId == id && !TerminalRunStatuses.Contains(x.Status), ct)
            || await dbContext.PendingQuestions.AnyAsync(x => x.ChatSessionId == id && x.State == (int)PendingQuestionState.Pending, ct)
            || await dbContext.SessionHistoryCompressionOperations.AnyAsync(x => x.ChatSessionId == id && (x.Status == 0 || x.Status == 1), ct))
            throw new BadHttpRequestException("Wait for this chat's activity to finish before deleting it.", 409);
        var notificationIds = dbContext.PendingQuestions.Where(x => x.ChatSessionId == id).Select(x => x.NotificationId)
            .Concat(dbContext.SessionHistoryMetrics.Where(x => x.ChatSessionId == id).Select(x => x.NotificationId));
        await dbContext.UserNotifications.Where(x => notificationIds.Contains(x.NotificationId)).ExecuteDeleteAsync(ct);
        await dbContext.Messages.Where(x => x.ChatSessionId == id).ExecuteDeleteAsync(ct);
        await dbContext.PendingQuestions.Where(x => x.ChatSessionId == id).ExecuteDeleteAsync(ct);
        await dbContext.SessionHistoryMetrics.Where(x => x.ChatSessionId == id).ExecuteDeleteAsync(ct);
        await dbContext.SessionContextCheckpoints.Where(x => x.ChatSessionId == id).ExecuteDeleteAsync(ct);
        await dbContext.SessionHistoryCompressionOperations.Where(x => x.ChatSessionId == id).ExecuteDeleteAsync(ct);
        await NavigationMembershipChangedAsync(agentId, userId, chat.ProjectId, null, ct);
        dbContext.ChatSessions.Remove(chat);
        await dbContext.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    // Connect holds the Route admission gate while this transaction runs.
    public async Task DeleteMessagePairAsync(string agentId, string userId, string chatSessionId, string messageId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(messageId)) throw new BadHttpRequestException("A message id is required.", 400);
        await using var tx = await dbContext.Database.BeginTransactionAsync(ct);
        var chat = await LockChatAsync(chatSessionId, ct);
        if (chat.AgentId != agentId || chat.UserId != userId || chat.Channel != (int)ChannelKind.App)
            throw new BadHttpRequestException("Chat session not found.", 404);

        var selected = await dbContext.Messages.SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId
            && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)ChannelKind.App && x.MessageId == messageId, ct);
        if (selected is null) throw new BadHttpRequestException("Message not found.", 404);
        if (string.IsNullOrWhiteSpace(selected.RunId))
            throw new BadHttpRequestException("This message has no complete question-and-answer pair.", 409);

        if (await dbContext.Runs.AnyAsync(x => x.ChatSessionId == chatSessionId && !TerminalRunStatuses.Contains(x.Status), ct)
            || await dbContext.PendingQuestions.AnyAsync(x => x.ChatSessionId == chatSessionId && x.State == (int)PendingQuestionState.Pending, ct)
            || await dbContext.SessionHistoryCompressionOperations.AnyAsync(x => x.ChatSessionId == chatSessionId && (x.Status == 0 || x.Status == 1), ct))
            throw new BadHttpRequestException("Wait for this chat's activity to finish before deleting messages.", 409);

        var pair = await dbContext.Messages.Where(x => x.ChatSessionId == chatSessionId && x.AgentId == agentId
            && x.UserId == userId && x.Channel == (int)ChannelKind.App && x.RunId == selected.RunId).ToListAsync(ct);
        if (pair.Count != 2
            || pair.Count(x => x.Role == (int)SessionMessageRole.User && x.Kind == (int)SessionMessageKind.User) != 1
            || pair.Count(x => x.Role == (int)SessionMessageRole.Assistant && x.Kind == (int)SessionMessageKind.Assistant) != 1)
            throw new BadHttpRequestException("This run has no unique question-and-answer pair.", 409);

        dbContext.Messages.RemoveRange(pair);
        var metric = await dbContext.SessionHistoryMetrics.SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId
            && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)ChannelKind.App, ct);
        if (metric is not null)
        {
            dbContext.SessionHistoryMetrics.Remove(metric);
            if (!string.IsNullOrWhiteSpace(metric.NotificationId))
            {
                var notification = await dbContext.UserNotifications.SingleOrDefaultAsync(x => x.UserId == userId
                    && x.NotificationId == metric.NotificationId, ct);
                if (notification is not null) dbContext.UserNotifications.Remove(notification);
            }
        }
        var checkpoint = await dbContext.SessionContextCheckpoints.SingleOrDefaultAsync(x => x.ChatSessionId == chatSessionId
            && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)ChannelKind.App, ct);
        if (checkpoint is not null) dbContext.SessionContextCheckpoints.Remove(checkpoint);

        var remaining = await dbContext.Messages.AsNoTracking().Where(x => x.ChatSessionId == chatSessionId
            && x.AgentId == agentId && x.UserId == userId && x.Channel == (int)ChannelKind.App
            && x.RunId != selected.RunId).OrderBy(x => x.Id).ToListAsync(ct);
        if (!chat.TitleIsManual)
        {
            var firstQuestion = remaining.FirstOrDefault(x => x.Role == (int)SessionMessageRole.User
                && x.Kind == (int)SessionMessageKind.User && !string.IsNullOrWhiteSpace(x.Content));
            chat.Title = firstQuestion is null ? "New chat" : GenerateChatTitle(firstQuestion.Content);
            chat.TitleGenerated = firstQuestion is not null;
        }
        chat.LastActivityAt = remaining.LastOrDefault()?.Timestamp ?? chat.CreatedAt;
        await dbContext.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static ChatSessionRecord ToChat(ChatSessionEntity x) => new(x.ChatSessionId, x.AgentId, x.Title, x.CreatedAt, x.LastActivityAt, ProjectId: x.ProjectId);
}
