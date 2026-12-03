using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Data;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class UserDataErasureTests(PostgresFixture postgres)
{
    [Fact]
    public async Task SettingsErasure_CapturesResources_RemovesProjectIndexes_AndFencesChildWrites()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("erasure_settings");
        var options = new DbContextOptionsBuilder<OpenParrot.Settings.Data.SettingsDbContext>().UseNpgsql(connection).Options;
        await using var db = new OpenParrot.Settings.Data.SettingsDbContext(options);
        await db.Database.MigrateAsync();
        db.Agents.Add(new OpenParrot.Settings.Data.AgentEntity { AgentId = "private", OwnerUserId = "deleted-user" });
        db.Agents.Add(new OpenParrot.Settings.Data.AgentEntity { AgentId = "shared" });
        db.Jobs.Add(new OpenParrot.Settings.Data.JobEntity { AgentId = "private", JobId = "private-job", CreatorUserId = "deleted-user" });
        db.Jobs.Add(new OpenParrot.Settings.Data.JobEntity { AgentId = "shared", JobId = "other-job", CreatorUserId = "other-user" });
        db.Add(new OpenParrot.Settings.Data.ProjectEntity { ProjectId = "private-project", UserId = "deleted-user" });
        db.Add(new OpenParrot.Settings.Data.ProjectSectionEntity { ProjectId = "private-project", Path = "secret.md", Text = "private index data" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var handler = new OpenParrot.Settings.Services.UserErasureHandler(db);
        var request = new UserErasureDispatchRequest("job", "deleted-user", "unused", 10);
        var capture = await handler.EraseAsync(request with { CollectAttachmentsOnly = true }, CancellationToken.None);
        Assert.Equal(["private"], capture.OwnedAgentIds);
        Assert.Equal("private-job", Assert.Single(capture.OwnedJobs).JobId);
        Assert.Equal(2, await db.Agents.CountAsync());
        request = request with { OwnedAgentIds = capture.OwnedAgentIds, OwnedJobs = capture.OwnedJobs };
        Assert.True((await handler.EraseAsync(request, CancellationToken.None)).Completed);
        Assert.Equal("shared", (await db.Agents.SingleAsync()).AgentId);
        Assert.Equal("other-job", (await db.Jobs.SingleAsync()).JobId);
        Assert.Empty(await db.Set<OpenParrot.Settings.Data.ProjectSectionEntity>().ToListAsync());
        db.ChangeTracker.Clear();
        db.Add(new OpenParrot.Settings.Data.ProjectSectionEntity { ProjectId = "private-project", Path = "late.md", Text = "late index data" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task RouteErasure_WaitsForClaims_ThenRemovesSchedulingAndIdempotency_WithoutTouchingOtherUsers()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("erasure_route");
        var options = new DbContextOptionsBuilder<OpenParrot.Route.Data.RouteDbContext>().UseNpgsql(connection).Options;
        await using var db = new OpenParrot.Route.Data.RouteDbContext(options);
        await db.Database.MigrateAsync();
        db.QueueItems.Add(new OpenParrot.Route.Data.RouteQueueItem { AgentId = "shared", UserId = "deleted-user", Message = "private", ProcessGeneration = "running" });
        db.QueueItems.Add(new OpenParrot.Route.Data.RouteQueueItem { AgentId = "shared", UserId = "other-user", Message = "keep" });
        db.RouteIdempotencyRecords.Add(new OpenParrot.Route.Data.RouteIdempotencyRecord { UserId = "deleted-user", IdempotencyKey = "old-request", RequestId = "already-completed", RequestHash = "hash", AgentId = "shared", QueueName = "shared" });
        db.ScheduledJobStates.Add(new OpenParrot.Route.Data.ScheduledJobStateEntity { AgentId = "shared", JobId = "private-job" });
        db.ScheduledJobStates.Add(new OpenParrot.Route.Data.ScheduledJobStateEntity { AgentId = "other-agent", JobId = "private-job" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenParrot:Attachments:RootPath"] = Path.GetTempPath() }).Build();
        var handler = new OpenParrot.Route.Services.UserErasureHandler(db, config);
        var request = new UserErasureDispatchRequest("job", "deleted-user", "unused", 10) { OwnedJobs = [new("shared", "private-job")] };
        Assert.False((await handler.EraseAsync(request with { CollectAttachmentsOnly = true }, CancellationToken.None)).Completed);
        Assert.Equal(2, await db.QueueItems.CountAsync());
        await db.QueueItems.Where(x => x.UserId == "deleted-user").ExecuteUpdateAsync(x => x.SetProperty(q => q.ExecutionCompleted, true));
        Assert.True((await handler.EraseAsync(request with { CollectAttachmentsOnly = true }, CancellationToken.None)).Completed);
        Assert.True((await handler.EraseAsync(request, CancellationToken.None)).Completed);
        Assert.Equal("other-user", (await db.QueueItems.SingleAsync()).UserId);
        Assert.Empty(await db.RouteIdempotencyRecords.ToListAsync());
        Assert.Equal("other-agent", (await db.ScheduledJobStates.SingleAsync()).AgentId);
        db.ChangeTracker.Clear();
        db.ScheduledJobStates.Add(new OpenParrot.Route.Data.ScheduledJobStateEntity { AgentId = "shared", JobId = "private-job" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        db.QueueItems.Add(new OpenParrot.Route.Data.RouteQueueItem { AgentId = "shared", UserId = "deleted-user", Message = "late" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task SessionErasure_CapturesFiles_AnonymizesRecords_AndFencesLateWrites()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("erasure_session");
        var options = new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options;
        await using var db = new SessionDbContext(options);
        await db.Database.MigrateAsync();
        var root = Path.Combine(Path.GetTempPath(), "erasure-test-attachments");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["OpenParrot:Attachments:RootPath"] = root }).Build();
        db.Messages.Add(new SessionMessageEntity { MessageId = "message", AgentId = "shared-agent", UserId = "deleted-user",
            Content = "private text", AttachmentsJson = JsonSerializer.Serialize(new[] { new { storagePath = Path.Combine(root, "file.bin") } }) });
        db.Messages.Add(new SessionMessageEntity { MessageId = "other", AgentId = "shared-agent", UserId = "other-user", Content = "keep" });
        db.UsageRecords.Add(new UsageRecordEntity { UsageId = "usage", RunId = "run", AgentId = "shared-agent", UserId = "deleted-user",
            ChatSessionId = "chat", StepId = "step", JobId = "job", CorrelationId = "correlation", Provider = "provider", Model = "model", InputTokens = 42 });
        db.AuditEvents.Add(new AuditEventEntity { EventId = "audit", Service = "identity", Scope = "auth", Action = "login", UserId = "deleted-user",
            AgentId = "shared-agent", Status = "success", Details = "email=private@example.test" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var handler = new UserErasureHandler(db, config);
        var request = new UserErasureDispatchRequest("job", "deleted-user", "unused", 10);
        var capture = await handler.EraseAsync(request with { CollectAttachmentsOnly = true }, CancellationToken.None);
        Assert.Contains("file.bin", capture.StorageKeys);
        Assert.Equal(2, await db.Messages.CountAsync());
        Assert.True((await handler.EraseAsync(request, CancellationToken.None)).Completed);
        Assert.Equal("other-user", (await db.Messages.SingleAsync()).UserId);
        var usage = await db.UsageRecords.SingleAsync();
        Assert.Null(usage.UserId); Assert.Null(usage.ChatSessionId); Assert.Null(usage.StepId);
        Assert.Null(usage.JobId); Assert.Null(usage.CorrelationId);
        Assert.Equal(UserErasureFence.Anonymous, usage.RunId);
        Assert.Equal(UserErasureFence.Anonymous, usage.AgentId);
        Assert.Equal(42, usage.InputTokens);
        var audit = await db.AuditEvents.SingleAsync();
        Assert.Null(audit.UserId); Assert.Null(audit.AgentId);
        Assert.Equal(UserErasureFence.RedactedDetails, audit.Details);
        db.ChangeTracker.Clear();
        db.Messages.Add(new SessionMessageEntity { MessageId = "late", AgentId = "shared-agent", UserId = "deleted-user", Content = "late private text" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        db.AuditEvents.Add(new AuditEventEntity { EventId = "late-audit", Service = "identity", Scope = "auth", Action = "login", UserId = "deleted-user",
            AgentId = "shared-agent", Status = "success", Details = "late private@example.test" });
        await db.SaveChangesAsync();
        var late = await db.AuditEvents.SingleAsync(x => x.EventId == "late-audit");
        Assert.Null(late.UserId); Assert.Null(late.AgentId);
        Assert.Equal(UserErasureFence.RedactedDetails, late.Details);
    }
}
