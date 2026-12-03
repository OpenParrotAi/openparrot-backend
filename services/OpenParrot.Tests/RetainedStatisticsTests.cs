using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Attachments;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class RetainedStatisticsTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly SessionRetentionCutoffs Cutoffs = new(Now.AddDays(-7), Now.AddDays(-30), Now.AddDays(-90), Now.AddDays(-730), 100);

    private async Task<SessionDbContext> DatabaseAsync()
    {
        var db = Context(await postgres.CreateDatabaseConnectionStringAsync("retained_statistics"));
        await db.Database.MigrateAsync();
        return db;
    }

    private static SessionDbContext Context(string connection, IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection);
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new SessionDbContext(options.Options);
    }

    private static RunEntity Run(string id, DateTimeOffset created, RunStatus status = RunStatus.Completed) => new()
    {
        RunId = id,
        AgentId = "agent",
        UserId = "user",
        Channel = (int)ChannelKind.App,
        CreatedAt = created,
        StartedAt = created,
        CompletedAt = status == RunStatus.Running ? null : created,
        Status = (int)status,
        FailureReason = "private error"
    };

    private static TaskEntity TaskRow(string id, DateTimeOffset created, AgentTaskStatus status = AgentTaskStatus.Done) => new()
    {
        TaskId = id,
        AgentId = "agent",
        UserId = "user",
        CreatedAt = created,
        StartedAt = created,
        FinishedAt = status == AgentTaskStatus.InProgress ? null : created,
        Status = (int)status,
        Title = "private title",
        Description = "private description",
        ResultSummary = "private result"
    };

    private static UsageRecordEntity Usage(string id, DateTimeOffset date) => new()
    {
        UsageId = id,
        RunId = id,
        AgentId = "agent",
        UserId = "user",
        Provider = "provider",
        Model = "model",
        OccurredAt = date,
        InputTokens = 100,
        OutputTokens = 20,
        EstimatedCost = 0.5m
    };

    private static StatisticsService Statistics(SessionDbContext db) => new(db, P2PolicyTestValues.SessionPolicy(), P2PolicyTestValues.TimeProviderAt(Now));

    [Fact]
    public void ExamplePolicySupportsTwoYearsAndRejectsUnboundedQueryRanges()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(P2PolicyTestValues.ExamplePolicySettings()).Build();
        var policy = new SessionPolicyOptions(configuration);
        Assert.Equal(730, policy.UsageDays);
        Assert.Equal(730, policy.MaximumStatisticsRangeDays);
        configuration["OpenParrot:Session:QueryLimits:MaximumStatisticsRangeDays"] = "731";
        Assert.Throws<InvalidOperationException>(() => new SessionPolicyOptions(configuration));
    }

    [Theory]
    [InlineData(ChannelKind.App)]
    [InlineData(ChannelKind.Telegram)]
    [InlineData(ChannelKind.Email)]
    [InlineData(ChannelKind.Web)]
    [InlineData(ChannelKind.Schedule)]
    public async Task CleanupPreservesMessagesPaginationAndAttachmentReferences(ChannelKind channel)
    {
        await using var db = await DatabaseAsync();
        var store = new SessionStore(db);
        var run = Run("old", Now.AddDays(-800));
        run.Channel = (int)channel;
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "retained.txt");
            var orphan = Path.Combine(root, "orphan.txt");
            await File.WriteAllTextAsync(file, "attachment");
            await File.WriteAllTextAsync(orphan, "orphan");
            File.SetLastWriteTimeUtc(file, Now.AddDays(-800).UtcDateTime);
            File.SetLastWriteTimeUtc(orphan, Now.AddDays(-800).UtcDateTime);
            var attachment = new MessageAttachment("attachment", AttachmentKind.Document, "text/plain", FileName: "retained.txt", SizeBytes: 10, StoragePath: file);
            await store.AddMessageAsync("agent", new SessionMessage("question", "user", "question", channel,
                Now.AddDays(-800), "old", SessionMessageRole.User, SessionMessageKind.User, [attachment]), default);
            var answer = await store.AddMessageAsync("agent", new SessionMessage("answer", "user", "answer", channel,
                Now.AddDays(-800).AddMinutes(1), "old", SessionMessageRole.Assistant, SessionMessageKind.Assistant), default);
            for (var i = 0; i < 2; i++)
                Assert.Equal(0, (await store.CleanupExpiredHistoryAsync(Cutoffs, default)).DeletedMessageCount);
            Assert.Empty(await db.Runs.ToListAsync());
            var page = await store.GetMessagesPageAsync("agent", "user", channel, 1, null, default, answer.ChatSessionId);
            Assert.Equal("answer", Assert.Single(page.Items).MessageId);
            Assert.NotNull(page.NextCursor);
            var older = await store.GetMessagesPageAsync("agent", "user", channel, 1, page.NextCursor, default, answer.ChatSessionId);
            Assert.Equal("question", Assert.Single(older.Items).MessageId);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["OpenParrot:Attachments:RootPath"] = root }).Build();
            var references = await store.GetAttachmentReferencesAsync(null, 100, config, default);
            Assert.Contains("retained.txt", references.StorageKeys);
            using var client = new HttpClient(new ReferencesHandler(references));
            var pruner = new AttachmentRetentionPruner(config, new ClientFactory(client), NullLogger<AttachmentRetentionPruner>.Instance);
            Assert.Equal(1, await pruner.DeleteExpiredUnreferencedFilesAsync(Now.AddDays(-30), default));
            Assert.True(File.Exists(file));
            Assert.False(File.Exists(orphan));
            if (channel == ChannelKind.App)
            {
                await store.DeleteMessagePairAsync("agent", "user", answer.ChatSessionId!, "question", default);
                Assert.Empty(await db.Messages.ToListAsync());
            }
            else
            {
                Assert.Equal(2, (await store.ClearMessagesAsync("agent", "user", channel, default, answer.ChatSessionId)).DeletedMessageCount);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task StatisticsSurviveCleanupAndRespectRetentionAndSelectedRange()
    {
        await using var db = await DatabaseAsync();
        var dates = new[] { Now.AddDays(-731), Now.AddDays(-730), Now.AddDays(-365), Now.AddDays(-90), Now.AddDays(-8), Now.AddDays(-1), Now };
        for (var i = 0; i < dates.Length; i++)
        {
            db.Runs.Add(Run($"run-{i}", dates[i], i == 3 ? RunStatus.Failed : RunStatus.Completed));
            db.Tasks.Add(TaskRow($"task-{i}", dates[i], i == 3 ? AgentTaskStatus.Failed : AgentTaskStatus.Done));
            db.UsageRecords.Add(Usage($"run-{i}", dates[i]));
        }
        db.Runs.Add(Run("active", Now.AddDays(-800), RunStatus.Running));
        db.Tasks.Add(TaskRow("active", Now.AddDays(-800), AgentTaskStatus.InProgress));
        await db.SaveChangesAsync();
        var stats = Statistics(db);
        var before = await stats.GetOverviewAsync(Now.AddDays(-730), Now, default);
        var providers = await stats.GetUsageByProviderAsync(Now.AddDays(-730), Now, default);
        Assert.Equal(5, before.TaskTotal);
        Assert.Equal(5, before.RunTotal);
        var store = new SessionStore(db);
        await store.CleanupExpiredHistoryAsync(Cutoffs, default);
        await store.CleanupExpiredHistoryAsync(Cutoffs, default);
        var after = await stats.GetOverviewAsync(Now.AddDays(-730), Now, default);
        Assert.Equal(before.RunTotal, after.RunTotal);
        Assert.Equal(before.RunsByStatus, after.RunsByStatus);
        Assert.Equal(before.TasksByStatus, after.TasksByStatus);
        Assert.Equal(before.TaskTotal, after.TaskTotal);
        Assert.Equal(before.UserCount, after.UserCount);
        Assert.Equal(before.AgentCount, after.AgentCount);
        Assert.Equal(before.InputTokens, after.InputTokens);
        Assert.Equal(before.OutputTokens, after.OutputTokens);
        Assert.Equal(before.EstimatedCost, after.EstimatedCost);
        Assert.Equal(providers, await stats.GetUsageByProviderAsync(Now.AddDays(-730), Now, default));
        Assert.Equal(4, await db.RunStatistics.CountAsync());
        Assert.Equal(4, await db.TaskStatistics.CountAsync());
        Assert.Equal(6, await db.UsageRecords.CountAsync());
        Assert.True(await db.Runs.AnyAsync(x => x.RunId == "active"));
        Assert.True(await db.Tasks.AnyAsync(x => x.TaskId == "active"));
        Assert.Equal(3, (await stats.GetOverviewAsync(Now.AddDays(-90), Now, default)).RunTotal);
        Assert.Equal(4, (await stats.GetOverviewAsync(Now.AddDays(-365), Now, default)).TaskTotal);
    }

    [Fact]
    public async Task CurrentRowsTakePrecedenceOverArchivedRowsEvenOutsideTheRange()
    {
        await using var db = await DatabaseAsync();
        db.RunStatistics.Add(new() { RunId = "same", AgentId = "old-agent", UserId = "old-user", Status = (int)RunStatus.Failed, CreatedAt = Now.AddDays(-100) });
        db.TaskStatistics.Add(new() { TaskId = "same", AgentId = "old-agent", UserId = "old-user", Status = (int)AgentTaskStatus.Failed, CreatedAt = Now.AddDays(-100) });
        db.Runs.Add(Run("same", Now.AddDays(-1)));
        db.Tasks.Add(TaskRow("same", Now.AddDays(-1)));
        await db.SaveChangesAsync();
        var stats = Statistics(db);
        var all = await stats.GetOverviewAsync(Now.AddDays(-730), Now, default);
        Assert.Equal(1, all.RunTotal);
        Assert.Equal(1, all.TaskTotal);
        Assert.Equal(1, all.RunsByStatus[nameof(RunStatus.Completed)]);
        Assert.False(all.RunsByStatus.ContainsKey(nameof(RunStatus.Failed)));
        var old = await stats.GetOverviewAsync(Now.AddDays(-730), Now.AddDays(-50), default);
        Assert.Equal(0, old.RunTotal);
        Assert.Equal(0, old.TaskTotal);
        // If an existing ID is archived again, the latest authoritative values replace the old archive.
        await new SessionStore(db).CleanupExpiredHistoryAsync(Cutoffs with { TerminalContent = Now }, default);
        var archived = await stats.GetOverviewAsync(Now.AddDays(-730), Now, default);
        Assert.Equal(1, archived.RunTotal);
        Assert.Equal(1, archived.RunsByStatus[nameof(RunStatus.Completed)]);
        Assert.Equal(1, archived.TasksByStatus[nameof(AgentTaskStatus.Done)]);
    }

    [Fact]
    public async Task FailedArchiveRollsBackTechnicalDeletionAndEarlierArchives()
    {
        await using var db = await DatabaseAsync();
        db.Runs.Add(Run("run", Now.AddDays(-10)));
        db.Tasks.Add(TaskRow("task", Now.AddDays(-10)));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"TaskStatistics\" ADD CONSTRAINT fail_archive CHECK (false)");
        await Assert.ThrowsAsync<DbUpdateException>(() => new SessionStore(db).CleanupExpiredHistoryAsync(Cutoffs, default));
        await using var verification = Context(db.Database.GetConnectionString()!);
        Assert.Equal(1, await verification.Runs.CountAsync());
        Assert.Equal(1, await verification.Tasks.CountAsync());
        Assert.Empty(await verification.RunStatistics.ToListAsync());
        Assert.Empty(await verification.TaskStatistics.ToListAsync());
    }

    [Fact]
    public async Task AccountErasureRemovesArchivesAndRejectsLateRecreation()
    {
        await using var db = await DatabaseAsync();
        db.Runs.Add(Run("run", Now.AddDays(-10)));
        db.Tasks.Add(TaskRow("task", Now.AddDays(-10)));
        await db.SaveChangesAsync();
        await new SessionStore(db).CleanupExpiredHistoryAsync(Cutoffs, default);
        db.ChangeTracker.Clear();
        Assert.True((await new UserErasureHandler(db).EraseAsync(new("erasure", "user", "anonymous", 100), default)).Completed);
        Assert.Empty(await db.RunStatistics.ToListAsync());
        Assert.Empty(await db.TaskStatistics.ToListAsync());
        db.RunStatistics.Add(new() { RunId = "late", AgentId = "agent", UserId = "user", CreatedAt = Now });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task ConcurrentErasureWaitsForArchiveAndThenRemovesIt()
    {
        await using var db = await DatabaseAsync();
        db.Runs.Add(Run("run", Now.AddDays(-10)));
        db.Tasks.Add(TaskRow("task", Now.AddDays(-10)));
        await db.SaveChangesAsync();
        var gate = new ArchiveGate();
        await using var cleanupDb = Context(db.Database.GetConnectionString()!, gate);
        await using var erasureDb = Context(db.Database.GetConnectionString()!);
        var cleanup = new SessionStore(cleanupDb).CleanupExpiredHistoryAsync(Cutoffs, default);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var erasure = new UserErasureHandler(erasureDb).EraseAsync(new("erasure", "user", "anonymous", 100), default);
        gate.Release.TrySetResult();
        await Task.WhenAll(cleanup, erasure).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True((await erasure).Completed);
        Assert.Empty(await db.RunStatistics.AsNoTracking().ToListAsync());
        Assert.Empty(await db.TaskStatistics.AsNoTracking().ToListAsync());
        Assert.Empty(await db.Runs.AsNoTracking().ToListAsync());
    }

    private sealed class ArchiveGate : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"RunStatistics\"", StringComparison.Ordinal))
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }

    private sealed class ReferencesHandler(AttachmentReferencePage references) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(references) });
    }
    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
