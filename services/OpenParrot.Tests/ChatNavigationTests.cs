using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class ChatNavigationTests(PostgresFixture postgres)
{
    private const string Group = SessionStore.UnassignedChatGroup;
    private const string Project = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly CancellationToken Ct = CancellationToken.None;

    private async Task<SessionDbContext> DatabaseAsync()
    {
        var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("navigation")).Options);
        await db.Database.MigrateAsync();
        return db;
    }

    private static async Task<ChatNavigationGroup> Settings(SessionStore store, string key = Group) =>
        (await store.GetChatNavigationAsync("agent", "user", null, Ct)).Single(x => x.GroupKey == key);

    [Fact]
    public async Task MigrationPreservesExistingChatsAndActivityOrder()
    {
        await using var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("navigation_upgrade")).Options);
        await db.GetService<IMigrator>().MigrateAsync("20261010125551_UserAccountErasure", Ct);
        var time = DateTimeOffset.UtcNow;
        var agent = "agent";
        var user = "user";
        var title = "Existing chat";
        var id = "existing";
        var channel = (int)ChannelKind.App;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ChatSessions" ("ChatSessionId", "AgentId", "UserId", "Channel", "Title", "IsDefault", "TitleIsManual", "TitleGenerated", "CreatedAt", "LastActivityAt")
            VALUES ({id}, {agent}, {user}, {channel}, {title}, false, true, false, {time}, {time})
            """, Ct);
        await db.Database.MigrateAsync(Ct);
        var store = new SessionStore(db);
        var settings = await Settings(store);
        Assert.Null(settings.Collapsed);
        Assert.False(settings.ManualOrder);
        Assert.Equal(0, settings.Revision);
        var chat = Assert.Single((await store.ListGroupChatsAsync(agent, user, Group, null, 30, null, null, Ct)).Items);
        Assert.Equal(id, chat.ChatSessionId);
        Assert.Equal(title, chat.Title);
        Assert.Null((await db.ChatSessions.SingleAsync()).SortPosition);
        Assert.Empty(await db.ChatNavigationGroups.ToListAsync());
    }

    [Fact]
    public async Task ConcurrentClientsCannotOverwriteTheSameGroupRevision()
    {
        await using var firstDb = await DatabaseAsync();
        var first = new SessionStore(firstDb);
        await first.CreateChatAsync("agent", "user", Ct);
        var settings = await Settings(first);
        await using var secondDb = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(firstDb.Database.GetConnectionString()!).Options);
        var second = new SessionStore(secondDb);
        async Task<bool> Save(SessionStore store, bool collapsed)
        {
            try { await store.UpdateChatNavigationAsync("agent", "user", Group, new(settings.Revision, collapsed), Ct); return true; }
            catch (BadHttpRequestException error) when (error.StatusCode == 409) { return false; }
        }
        var results = await Task.WhenAll(Save(first, true), Save(second, false));
        Assert.Single(results, result => result);
        Assert.Equal(settings.Revision + 1, (await Settings(first)).Revision);
    }

    [Fact]
    public async Task GroupsCountAllChatsAndSearchLiteralTitlesBeyondFirstPage()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var oldest = await store.CreateChatAsync("agent", "user", Ct);
        await store.RenameChatAsync("agent", "user", oldest.ChatSessionId, "Old %_Plan", Ct);
        for (var i = 0; i < 35; i++) await store.CreateChatAsync("agent", "user", Ct);
        var projectChat = await store.CreateChatAsync("agent", "user", Ct);
        await store.AssignProjectAsync("user", "agent", projectChat.ChatSessionId, Project, Ct);
        await store.CreateChatAsync("agent", "other", Ct);
        await store.CreateChatAsync("other-agent", "user", Ct);
        var groups = await store.GetChatNavigationAsync("agent", "user", "%_pLAN", Ct);
        Assert.Equal(36, groups.Single(x => x.GroupKey == Group).TotalCount);
        Assert.Equal(1, groups.Single(x => x.GroupKey == Group).MatchingCount);
        Assert.Equal(0, groups.Single(x => x.GroupKey == Project).MatchingCount);
        var result = await store.ListGroupChatsAsync("agent", "user", Group, "%_plan", 30, null, null, Ct);
        Assert.Equal(oldest.ChatSessionId, Assert.Single(result.Items).ChatSessionId);
        Assert.Empty(await store.GetChatNavigationAsync("agent", "nobody", null, Ct));
        Assert.Null(await store.GetNavigationChatAsync("other-agent", "user", oldest.ChatSessionId, Ct));
        Assert.Null(await store.GetNavigationChatAsync("agent", "other", oldest.ChatSessionId, Ct));
        Assert.NotNull(await store.GetNavigationChatAsync("agent", "user", oldest.ChatSessionId, Ct));
    }

    [Fact]
    public async Task FirstMoveFreezesWholeGroupAndNewChatsPrependWithoutActivityResorting()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var a = await store.CreateChatAsync("agent", "user", Ct);
        var b = await store.CreateChatAsync("agent", "user", Ct);
        var c = await store.CreateChatAsync("agent", "user", Ct);
        var before = await store.ListGroupChatsAsync("agent", "user", Group, null, 1, null, null, Ct);
        Assert.Equal(c.ChatSessionId, Assert.Single(before.Items).ChatSessionId);
        var settings = await Settings(store);
        var moved = await store.MoveNavigationChatAsync("agent", "user", Group, new(settings.Revision, a.ChatSessionId, "up"), Ct);
        Assert.True(moved.ManualOrder);
        Assert.Equal(new[] { c.ChatSessionId, a.ChatSessionId, b.ChatSessionId },
            (await store.ListGroupChatsAsync("agent", "user", Group, null, 10, null, null, Ct)).Items.Select(x => x.ChatSessionId));
        db.ChangeTracker.Clear();
        await db.ChatSessions.Where(x => x.ChatSessionId == b.ChatSessionId).ExecuteUpdateAsync(x => x.SetProperty(c => c.LastActivityAt, DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.Equal(c.ChatSessionId, (await store.ListGroupChatsAsync("agent", "user", Group, null, 1, null, null, Ct)).Items[0].ChatSessionId);
        var d = await store.CreateChatAsync("agent", "user", Ct);
        Assert.Equal(new[] { d.ChatSessionId, c.ChatSessionId, a.ChatSessionId, b.ChatSessionId },
            (await store.ListGroupChatsAsync("agent", "user", Group, null, 10, null, null, Ct)).Items.Select(x => x.ChatSessionId));
        settings = await Settings(store);
        await store.UpdateChatNavigationAsync("agent", "user", Group, new(settings.Revision, ResetOrder: true), Ct);
        Assert.False((await Settings(store)).ManualOrder);
        Assert.Equal(b.ChatSessionId, (await store.ListGroupChatsAsync("agent", "user", Group, null, 1, null, null, Ct)).Items[0].ChatSessionId);
        Assert.All(await db.ChatSessions.AsNoTracking().ToListAsync(), chat => Assert.Null(chat.SortPosition));
    }

    [Fact]
    public async Task RelativeMovesSupportBeforeAfterAndRejectForeignOrCrossGroupIds()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var a = await store.CreateChatAsync("agent", "user", Ct);
        var b = await store.CreateChatAsync("agent", "user", Ct);
        var c = await store.CreateChatAsync("agent", "user", Ct);
        var foreign = await store.CreateChatAsync("agent", "other", Ct);
        var settings = await Settings(store);
        settings = await store.MoveNavigationChatAsync("agent", "user", Group, new(settings.Revision, a.ChatSessionId, "before", c.ChatSessionId), Ct);
        Assert.Equal(new[] { a.ChatSessionId, c.ChatSessionId, b.ChatSessionId },
            (await store.ListGroupChatsAsync("agent", "user", Group, null, 10, null, null, Ct)).Items.Select(x => x.ChatSessionId));
        settings = await store.MoveNavigationChatAsync("agent", "user", Group, new(settings.Revision, a.ChatSessionId, "after", b.ChatSessionId), Ct);
        Assert.Equal(a.ChatSessionId, (await store.ListGroupChatsAsync("agent", "user", Group, null, 10, null, null, Ct)).Items[^1].ChatSessionId);
        Assert.Equal(404, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.MoveNavigationChatAsync("agent", "user", Group,
            new(settings.Revision, foreign.ChatSessionId, "up"), Ct))).StatusCode);
        db.ChangeTracker.Clear();
        await store.AssignProjectAsync("user", "agent", c.ChatSessionId, Project, Ct);
        settings = await Settings(store);
        Assert.Equal(404, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.MoveNavigationChatAsync("agent", "user", Group,
            new(settings.Revision, a.ChatSessionId, "before", c.ChatSessionId), Ct))).StatusCode);
        db.ChangeTracker.Clear();
        settings = await Settings(store);
        Assert.Equal(400, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.MoveNavigationChatAsync("agent", "user", Group,
            new(settings.Revision, a.ChatSessionId, "sideways"), Ct))).StatusCode);
    }

    [Fact]
    public async Task TwoClientsShareCollapseAndDetectStaleMovesAndMembershipChanges()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var a = await store.CreateChatAsync("agent", "user", Ct);
        await store.CreateChatAsync("agent", "user", Ct);
        var original = await Settings(store);
        await using var secondDb = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(db.Database.GetConnectionString()!).Options);
        var second = new SessionStore(secondDb);
        await store.UpdateChatNavigationAsync("agent", "user", Group, new(original.Revision, Collapsed: true), Ct);
        Assert.True((await Settings(second)).Collapsed);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => second.MoveNavigationChatAsync("agent", "user", Group,
            new(original.Revision, a.ChatSessionId, "up"), Ct))).StatusCode);
        secondDb.ChangeTracker.Clear();
        var current = await Settings(second);
        await second.UpdateChatNavigationAsync("agent", "user", Group, new(current.Revision, Collapsed: false), Ct);
        Assert.False((await Settings(store)).Collapsed);
        current = await Settings(store);
        await store.CreateChatAsync("agent", "user", Ct);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => second.UpdateChatNavigationAsync("agent", "user", Group,
            new(current.Revision, Collapsed: true), Ct))).StatusCode);
    }

    [Fact]
    public async Task CursorsAreScopedToUserAgentGroupSearchModeAndRevision()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var a = await store.CreateChatAsync("agent", "user", Ct);
        await store.CreateChatAsync("agent", "user", Ct);
        var page = await store.ListGroupChatsAsync("agent", "user", Group, null, 1, null, null, Ct);
        Assert.NotNull(page.NextCursor);
        Assert.Equal(a.ChatSessionId, Assert.Single((await store.ListGroupChatsAsync("agent", "user", Group, null, 1, page.NextCursor, null, Ct)).Items).ChatSessionId);
        foreach (var args in new[] { ("other", "user", Group, ""), ("agent", "other", Group, ""), ("agent", "user", Project, ""), ("agent", "user", Group, "new") })
            Assert.Equal(400, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.ListGroupChatsAsync(args.Item1, args.Item2, args.Item3, args.Item4, 1, page.NextCursor, null, Ct))).StatusCode);
        var settings = await Settings(store);
        await store.MoveNavigationChatAsync("agent", "user", Group, new(settings.Revision, a.ChatSessionId, "up"), Ct);
        Assert.Equal(409, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.ListGroupChatsAsync("agent", "user", Group, null, 1, page.NextCursor, null, Ct))).StatusCode);
        var manual = await store.ListGroupChatsAsync("agent", "user", Group, null, 1, null, null, Ct);
        Assert.Single((await store.ListGroupChatsAsync("agent", "user", Group, null, 1, manual.NextCursor, null, Ct)).Items);
        Assert.Equal(400, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.ListGroupChatsAsync("agent", "user", Group, null, 1, "bad", null, Ct))).StatusCode);
        Assert.Equal(400, (await Assert.ThrowsAsync<BadHttpRequestException>(() => store.GetChatNavigationAsync("agent", "user", new string('x', 121), Ct))).StatusCode);
    }

    [Fact]
    public async Task AssignmentPrependsToManualTargetAndDeletionKeepsRemainingOrder()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var a = await store.CreateChatAsync("agent", "user", Ct);
        var b = await store.CreateChatAsync("agent", "user", Ct);
        var c = await store.CreateChatAsync("agent", "user", Ct);
        await store.AssignProjectAsync("user", "agent", a.ChatSessionId, Project, Ct);
        await store.AssignProjectAsync("user", "agent", b.ChatSessionId, Project, Ct);
        var settings = await Settings(store, Project);
        await store.MoveNavigationChatAsync("agent", "user", Project, new(settings.Revision, a.ChatSessionId, "up"), Ct);
        db.ChangeTracker.Clear();
        await store.AssignProjectAsync("user", "agent", c.ChatSessionId, Project, Ct);
        Assert.Equal(new[] { c.ChatSessionId, a.ChatSessionId, b.ChatSessionId },
            (await store.ListGroupChatsAsync("agent", "user", Project, null, 10, null, null, Ct)).Items.Select(x => x.ChatSessionId));
        await store.DeleteChatAsync("agent", "user", a.ChatSessionId, Ct);
        Assert.Equal(new[] { c.ChatSessionId, b.ChatSessionId },
            (await store.ListGroupChatsAsync("agent", "user", Project, null, 10, null, null, Ct)).Items.Select(x => x.ChatSessionId));
        await store.DeleteChatAsync("agent", "user", b.ChatSessionId, Ct);
        await store.DeleteChatAsync("agent", "user", c.ChatSessionId, Ct);
        Assert.Empty(await store.GetChatNavigationAsync("agent", "user", null, Ct));
    }

    [Fact]
    public async Task UserErasureDeletesNavigationAndFencesRecreation()
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        await store.CreateChatAsync("agent", "user", Ct);
        await store.CreateChatAsync("agent", "other", Ct);
        db.ChangeTracker.Clear();
        var handler = new UserErasureHandler(db);
        Assert.True((await handler.EraseAsync(new("job", "user", "anonymous", 100), Ct)).Completed);
        Assert.Equal("other", Assert.Single(await db.ChatNavigationGroups.AsNoTracking().ToListAsync()).UserId);
        db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateChatAsync("agent", "user", Ct));
        db.ChangeTracker.Clear();
        Assert.Empty(await store.GetChatNavigationAsync("agent", "user", null, Ct));
    }
}
