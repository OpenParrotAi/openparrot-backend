using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Session.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Session.Services;

public sealed partial class SessionStore
{
    public const string UnassignedChatGroup = "unassigned";

    public static string ValidateChatGroup(string groupKey)
    {
        if (groupKey != UnassignedChatGroup && !Guid.TryParseExact(groupKey, "N", out _))
            throw new BadHttpRequestException("Invalid chat group.");
        return groupKey == UnassignedChatGroup ? groupKey : groupKey.ToLowerInvariant();
    }

    private static string ChatGroupKey(string? projectId) => projectId ?? UnassignedChatGroup;

    private static string ChatSearch(string? search)
    {
        search = search?.Trim() ?? "";
        if (search.Length > 120) throw new BadHttpRequestException("Search must not exceed 120 characters.");
        return search.ToLowerInvariant();
    }

    private IQueryable<ChatSessionEntity> NavigationChats(string agent, string user, string? groupKey = null) =>
        dbContext.ChatSessions.AsNoTracking().Where(x => x.UserId == user && x.AgentId == agent
            && x.Channel == (int)ChannelKind.App && (groupKey == null
                || x.ProjectId == (groupKey == UnassignedChatGroup ? null : groupKey)));

    // All membership/order writers acquire this lock before any chat row lock.
    private Task LockChatNavigationAsync(string agent, string user, CancellationToken ct)
    {
        var key = $"chat-navigation:{user}:{agent}";
        return dbContext.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    private async Task<ChatNavigationGroupEntity> NavigationSettingsAsync(string agent, string user, string key, CancellationToken ct)
    {
        var settings = await dbContext.ChatNavigationGroups.SingleOrDefaultAsync(x => x.UserId == user
            && x.AgentId == agent && x.GroupKey == key, ct);
        if (settings is not null)
        {
            await dbContext.Entry(settings).ReloadAsync(ct);
            return settings;
        }
        settings = new() { UserId = user, AgentId = agent, GroupKey = key };
        dbContext.ChatNavigationGroups.Add(settings);
        return settings;
    }

    private async Task NavigationMembershipChangedAsync(string agent, string user, string? project, ChatSessionEntity? incoming, CancellationToken ct)
    {
        var key = ChatGroupKey(project);
        var settings = await NavigationSettingsAsync(agent, user, key, ct);
        settings.Revision++;
        if (incoming is null) return;
        incoming.SortPosition = null;
        if (!settings.ManualOrder) return;
        await NavigationChats(agent, user, key).Where(x => x.ChatSessionId != incoming.ChatSessionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SortPosition, x => x.SortPosition + 1), ct);
        incoming.SortPosition = 0;
    }

    public async Task<IReadOnlyList<ChatNavigationGroup>> GetChatNavigationAsync(string agent, string user, string? search, CancellationToken ct)
    {
        var term = ChatSearch(search);
        await using var tx = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var counts = await NavigationChats(agent, user).GroupBy(x => x.ProjectId)
            .Select(g => new { ProjectId = g.Key, Total = g.Count(), Matching = g.Count(x => term == "" || x.Title.ToLower().Contains(term)) })
            .ToListAsync(ct);
        var settings = await dbContext.ChatNavigationGroups.AsNoTracking().Where(x => x.UserId == user && x.AgentId == agent).ToListAsync(ct);
        await tx.CommitAsync(ct);
        return counts.Select(g =>
        {
            var key = ChatGroupKey(g.ProjectId);
            var saved = settings.Find(x => x.GroupKey == key);
            return new ChatNavigationGroup(key, g.ProjectId, g.Total, g.Matching, saved?.Collapsed, saved?.ManualOrder ?? false, saved?.Revision ?? 0);
        }).ToArray();
    }

    public async Task<ChatSessionRecord?> GetNavigationChatAsync(string agent, string user, string chatId, CancellationToken ct)
    {
        var rows = await NavigationChats(agent, user).Where(x => x.ChatSessionId == chatId).ToListAsync(ct);
        return (await ChatRecordsWithStatusAsync(rows, ct)).SingleOrDefault();
    }

    private sealed record NavigationCursor(long Revision, bool Manual, long Value, long Id, string Scope);

    private static string NavigationCursorScope(string agent, string user, string key, string term) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { agent, user, key, term })));

    private static NavigationCursor DecodeNavigationCursor(string value, string scope, long revision, bool manual)
    {
        NavigationCursor? cursor;
        try
        {
            if (value.Length > 512) throw new FormatException();
            cursor = JsonSerializer.Deserialize<NavigationCursor>(Convert.FromBase64String(value));
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            throw new BadHttpRequestException("Invalid pagination cursor.");
        }
        if (cursor is null || cursor.Scope != scope || cursor.Id <= 0 || cursor.Value < 0
            || (!manual && cursor.Value > DateTimeOffset.MaxValue.UtcTicks))
            throw new BadHttpRequestException("Invalid pagination cursor.");
        if (cursor.Revision != revision || cursor.Manual != manual)
            throw new BadHttpRequestException("Chat group changed. Reload before continuing.", 409);
        return cursor;
    }

    public async Task<CursorPage<ChatSessionRecord>> ListGroupChatsAsync(string agent, string user, string groupKey,
        string? search, int limit, string? cursor, long? revision, CancellationToken ct)
    {
        var key = ValidateChatGroup(groupKey);
        var term = ChatSearch(search);
        if (limit is < 1 or > 100 || revision < 0) throw new BadHttpRequestException("Invalid chat list request.");
        await using var tx = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var settings = await dbContext.ChatNavigationGroups.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user && x.AgentId == agent && x.GroupKey == key, ct);
        var currentRevision = settings?.Revision ?? 0;
        var manual = settings?.ManualOrder ?? false;
        if (revision is not null && revision != currentRevision) throw new BadHttpRequestException("Chat group changed. Reload before continuing.", 409);
        var query = NavigationChats(agent, user, key).Where(x => term == "" || x.Title.ToLower().Contains(term));
        var scope = NavigationCursorScope(agent, user, key, term);
        if (!string.IsNullOrEmpty(cursor))
        {
            var decoded = DecodeNavigationCursor(cursor, scope, currentRevision, manual);
            if (manual) query = query.Where(x => x.SortPosition > decoded.Value || (x.SortPosition == decoded.Value && x.Id > decoded.Id));
            else
            {
                var time = new DateTimeOffset(decoded.Value, TimeSpan.Zero);
                query = query.Where(x => x.LastActivityAt < time || (x.LastActivityAt == time && x.Id < decoded.Id));
            }
        }
        var rows = await (manual ? query.OrderBy(x => x.SortPosition).ThenBy(x => x.Id)
            : query.OrderByDescending(x => x.LastActivityAt).ThenByDescending(x => x.Id)).Take(limit + 1).ToListAsync(ct);
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(rows.Count - 1);
        var chats = await ChatRecordsWithStatusAsync(rows, ct);
        var next = more ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new NavigationCursor(currentRevision, manual,
            manual ? rows[^1].SortPosition!.Value : rows[^1].LastActivityAt.UtcTicks, rows[^1].Id, scope))) : null;
        await tx.CommitAsync(ct);
        return new(chats, next);
    }

    private static void CheckNavigationRevision(long expected, ChatNavigationGroupEntity settings)
    {
        if (expected < 0) throw new BadHttpRequestException("Invalid revision.");
        if (settings.Revision != expected) throw new BadHttpRequestException("Chat group changed. Reload before saving.", 409);
    }

    private async Task<ChatNavigationGroup> NavigationRecordAsync(ChatNavigationGroupEntity settings, CancellationToken ct)
    {
        var count = await NavigationChats(settings.AgentId, settings.UserId, settings.GroupKey).CountAsync(ct);
        return new(settings.GroupKey, settings.GroupKey == UnassignedChatGroup ? null : settings.GroupKey, count, count,
            settings.Collapsed, settings.ManualOrder, settings.Revision);
    }

    public async Task<ChatNavigationGroup> UpdateChatNavigationAsync(string agent, string user, string groupKey, ChatNavigationGroupUpdate request, CancellationToken ct)
    {
        var key = ValidateChatGroup(groupKey);
        if (request.Collapsed is null && !request.ResetOrder) throw new BadHttpRequestException("A group change is required.");
        await using var tx = await dbContext.Database.BeginTransactionAsync(ct);
        await LockChatNavigationAsync(agent, user, ct);
        if (!await NavigationChats(agent, user, key).AnyAsync(ct)) throw new BadHttpRequestException("Chat group not found.", 404);
        var settings = await NavigationSettingsAsync(agent, user, key, ct);
        CheckNavigationRevision(request.Revision, settings);
        if (request.Collapsed is not null) settings.Collapsed = request.Collapsed;
        if (request.ResetOrder)
        {
            settings.ManualOrder = false;
            await NavigationChats(agent, user, key).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SortPosition, (long?)null), ct);
        }
        settings.Revision++;
        await dbContext.SaveChangesAsync(ct);
        var record = await NavigationRecordAsync(settings, ct);
        await tx.CommitAsync(ct);
        return record;
    }

    public async Task<ChatNavigationGroup> MoveNavigationChatAsync(string agent, string user, string groupKey, ChatNavigationMove request, CancellationToken ct)
    {
        var key = ValidateChatGroup(groupKey);
        if (string.IsNullOrWhiteSpace(request.ChatSessionId) || request.ChatSessionId.Length > 64
            || request.Placement is not ("up" or "down" or "before" or "after")
            || (request.Placement is "before" or "after"
                ? string.IsNullOrWhiteSpace(request.TargetChatSessionId) || request.TargetChatSessionId.Length > 64
                : request.TargetChatSessionId is not null)) throw new BadHttpRequestException("Invalid chat move.");
        await using var tx = await dbContext.Database.BeginTransactionAsync(ct);
        await LockChatNavigationAsync(agent, user, ct);
        var settings = await NavigationSettingsAsync(agent, user, key, ct);
        CheckNavigationRevision(request.Revision, settings);
        var query = NavigationChats(agent, user, key);
        var rows = await (settings.ManualOrder ? query.OrderBy(x => x.SortPosition).ThenBy(x => x.Id)
            : query.OrderByDescending(x => x.LastActivityAt).ThenByDescending(x => x.Id)).ToListAsync(ct);
        var from = rows.FindIndex(x => x.ChatSessionId == request.ChatSessionId);
        if (from < 0) throw new BadHttpRequestException("Chat not found in this group.", 404);
        var target = request.Placement switch
        {
            "up" => Math.Max(0, from - 1),
            "down" => Math.Min(rows.Count - 1, from + 1),
            _ => rows.FindIndex(x => x.ChatSessionId == request.TargetChatSessionId)
        };
        if (target < 0) throw new BadHttpRequestException("Target chat not found in this group.", 404);
        var moving = rows[from];
        if (target != from)
        {
            rows.RemoveAt(from);
            if (request.Placement is "before" or "after")
            {
                target = rows.FindIndex(x => x.ChatSessionId == request.TargetChatSessionId);
                if (request.Placement == "after") target++;
            }
            rows.Insert(target, moving);
        }
        var orderedIds = rows.Select(x => x.ChatSessionId).ToArray();
        await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ChatSessions" AS chat SET "SortPosition" = ordered.position - 1
            FROM unnest({orderedIds}) WITH ORDINALITY AS ordered(chat_id, position)
            WHERE chat."ChatSessionId" = ordered.chat_id AND chat."UserId" = {user} AND chat."AgentId" = {agent}
            """, ct);
        settings.ManualOrder = true;
        settings.Revision++;
        await dbContext.SaveChangesAsync(ct);
        var record = await NavigationRecordAsync(settings, ct);
        await tx.CommitAsync(ct);
        return record;
    }
}
